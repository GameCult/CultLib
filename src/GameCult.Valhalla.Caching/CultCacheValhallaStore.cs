using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using GameCult.Caching;
using GameCult.Caching.MessagePack;

namespace GameCult.Valhalla.Caching
{
    /// <summary>
    /// Atomic, multi-key CultCache v4 directory store implementation of <see cref="IValhallaStore"/>.
    /// </summary>
    public sealed class CultCacheValhallaStore : IValhallaStore, IDisposable
    {
        private const int MaxCommitAttempts = 16;

        private static readonly string[] DefaultForbiddenStoreMarkers =
        {
            "run.cc",
            "player.cc",
            "run.cc.records",
            "player.cc.records"
        };

        private readonly string _directoryPath;
        private readonly bool _readOnly;
        private readonly CultCache _cache;
        private readonly object _commitLock = new object();

        /// <summary>
        /// Opens or creates a Valhalla CultCache v4 directory store at <paramref name="directoryPath"/>.
        /// </summary>
        public CultCacheValhallaStore(
            string directoryPath,
            bool readOnly = false,
            Func<DateTimeOffset>? clock = null,
            IEnumerable<string>? forbiddenStoreMarkers = null)
        {
            if (string.IsNullOrWhiteSpace(directoryPath))
            {
                throw new ArgumentException("DirectoryPath cannot be null or whitespace.", nameof(directoryPath));
            }

            string fullDir = Path.GetFullPath(directoryPath);
            ValidateDirectoryMarkers(fullDir, forbiddenStoreMarkers);

            if (readOnly && !Directory.Exists(fullDir))
            {
                throw new DirectoryNotFoundException($"Valhalla store directory does not exist: '{fullDir}'.");
            }
            if (!readOnly && !Directory.Exists(fullDir))
            {
                Directory.CreateDirectory(fullDir);
            }

            _directoryPath = fullDir;
            _readOnly = readOnly;

            string manifestPath = Path.Combine(fullDir, "valhalla.cc");
            var registry = CultDocumentRegistry.ForTypes(ValhallaDocuments.AllTypes);
            var cache = new CultCache(registry, CultCacheMessagePack.CreateCodec(registry))
            {
                FlushAttachedStoresOnDispose = false
            };
            if (clock != null)
            {
                cache.Clock = clock;
            }

            var backingStore = new DirectoryMessagePackBackingStore(manifestPath, readOnly: readOnly)
            {
                FlushOnDispose = false
            };

            try
            {
                cache.AddBackingStore(backingStore);
            }
            catch
            {
                backingStore.Dispose();
                cache.Dispose();
                throw;
            }

            _cache = cache;
        }

        /// <summary>Root directory containing <c>valhalla.cc</c> and <c>valhalla.cc.records/</c>.</summary>
        public string DirectoryPath => _directoryPath;

        /// <summary>True when opened in read-only mode.</summary>
        public bool IsReadOnly => _readOnly;

        /// <inheritdoc />
        public void Dispose()
        {
            _cache.Dispose();
        }

        /// <inheritdoc />
        public void Refresh()
        {
            lock (_commitLock)
            {
                _cache.PullAllBackingStoresAsync().GetAwaiter().GetResult();
            }
        }

        /// <inheritdoc />
        public bool SeedChampion(ChampionSlot seed)
        {
            if (seed == null) throw new ArgumentNullException(nameof(seed));
            ThrowIfReadOnly();

            var key = new CultRecordKey(ValhallaKeyEncoding.ChampionKey(seed.VerseId, seed.LeagueId, seed.ArchitectureId, seed.StrategyId));
            lock (_commitLock)
            {
                CultUpdateResult<ValhallaChampionDocument> result = _cache.Update<ValhallaChampionDocument>(
                    key,
                    existing => existing != null ? null : MapChampionToDoc(seed, overrideHistory: null),
                    maxAttempts: MaxCommitAttempts);

                if (result.Outcome == CultUpdateOutcome.LostRace)
                {
                    throw new InvalidOperationException($"SeedChampion lost race on '{key.Value}' after {MaxCommitAttempts} attempts.");
                }
                return result.Outcome == CultUpdateOutcome.Updated;
            }
        }

        /// <inheritdoc />
        public LeagueRosterState GetRoster(string verseId, string leagueId)
        {
            RequireScope(verseId, leagueId);

            var champions = _cache.GetAll<ValhallaChampionDocument>()
                .Where(d => string.Equals(d.VerseId, verseId, StringComparison.Ordinal) &&
                            string.Equals(d.LeagueId, leagueId, StringComparison.Ordinal))
                .OrderBy(d => d.ArchitectureId, StringComparer.Ordinal)
                .ThenBy(d => d.StrategyId, StringComparer.Ordinal)
                .Select(MapDocToChampion)
                .ToArray();

            var candidates = _cache.GetAll<ValhallaCandidateDocument>()
                .Where(d => string.Equals(d.VerseId, verseId, StringComparison.Ordinal) &&
                            string.Equals(d.LeagueId, leagueId, StringComparison.Ordinal))
                .OrderBy(d => d.BotId, StringComparer.Ordinal)
                .Select(MapDocToCandidate)
                .ToArray();

            var hypotheses = _cache.GetAll<ValhallaHypothesisDocument>()
                .Where(d => string.Equals(d.VerseId, verseId, StringComparison.Ordinal) &&
                            string.Equals(d.LeagueId, leagueId, StringComparison.Ordinal))
                .OrderBy(d => d.CreatedUtcTicks)
                .ThenBy(d => d.HypothesisId, StringComparer.Ordinal)
                .Select(MapDocToHypothesis)
                .ToArray();

            return new LeagueRosterState(verseId, leagueId, champions, candidates, hypotheses);
        }

        /// <inheritdoc />
        public bool TryPromoteChampion(
            string verseId,
            string leagueId,
            string architectureId,
            string strategyId,
            ChampionSlot nextChampion,
            string? expectedIncumbentBotId,
            HypothesisRecord hypothesis)
        {
            RequireScope(verseId, leagueId);
            if (string.IsNullOrWhiteSpace(architectureId)) throw new ArgumentException("ArchitectureId cannot be null or whitespace.", nameof(architectureId));
            if (string.IsNullOrWhiteSpace(strategyId)) throw new ArgumentException("StrategyId cannot be null or whitespace.", nameof(strategyId));
            if (nextChampion == null) throw new ArgumentNullException(nameof(nextChampion));
            if (hypothesis == null) throw new ArgumentNullException(nameof(hypothesis));
            ThrowIfReadOnly();

            if (!string.Equals(nextChampion.VerseId, verseId, StringComparison.Ordinal) ||
                !string.Equals(nextChampion.LeagueId, leagueId, StringComparison.Ordinal) ||
                !string.Equals(nextChampion.ArchitectureId, architectureId, StringComparison.Ordinal) ||
                !string.Equals(nextChampion.StrategyId, strategyId, StringComparison.Ordinal))
            {
                throw new ArgumentException("nextChampion scope does not match target lineage.", nameof(nextChampion));
            }
            if (!string.Equals(hypothesis.VerseId, verseId, StringComparison.Ordinal) ||
                !string.Equals(hypothesis.LeagueId, leagueId, StringComparison.Ordinal))
            {
                throw new ArgumentException("hypothesis scope does not match verseId/leagueId.", nameof(hypothesis));
            }
            if (string.IsNullOrWhiteSpace(nextChampion.EvalRunId))
            {
                throw new ArgumentException("nextChampion.EvalRunId cannot be null or whitespace for promotion.", nameof(nextChampion));
            }
            string? normalizedExpectedIncumbent = string.IsNullOrWhiteSpace(expectedIncumbentBotId)
                ? null
                : expectedIncumbentBotId;
            if (normalizedExpectedIncumbent != null &&
                string.Equals(nextChampion.BotId, normalizedExpectedIncumbent, StringComparison.Ordinal))
            {
                throw new ArgumentException(
                    $"nextChampion.BotId '{nextChampion.BotId}' cannot equal expectedIncumbentBotId.",
                    nameof(nextChampion));
            }
            if (Math.Abs(nextChampion.ConservativeScore - (nextChampion.Mu - 3.0 * nextChampion.Sigma)) > 1e-6)
            {
                throw new ArgumentException(
                    $"nextChampion.ConservativeScore ({nextChampion.ConservativeScore}) must match Mu - 3 * Sigma ({nextChampion.Mu - 3.0 * nextChampion.Sigma}).",
                    nameof(nextChampion));
            }

            var champKey = new CultRecordKey(ValhallaKeyEncoding.ChampionKey(verseId, leagueId, architectureId, strategyId));
            var hypKey = new CultRecordKey(ValhallaKeyEncoding.HypothesisKey(verseId, leagueId, hypothesis.HypothesisId));
            var candKey = new CultRecordKey(ValhallaKeyEncoding.CandidateKey(verseId, leagueId, nextChampion.BotId));
            var runKey = new CultRecordKey(ValhallaKeyEncoding.RunSummaryKey(verseId, leagueId, nextChampion.EvalRunId));
            var telemetryKey = new CultRecordKey(ValhallaKeyEncoding.RunTelemetryKey(verseId, leagueId, nextChampion.EvalRunId));

            lock (_commitLock)
            {
                _cache.PullAllBackingStoresAsync().GetAwaiter().GetResult();

                for (int attempt = 1; attempt <= MaxCommitAttempts; attempt++)
                {
                    ValhallaChampionDocument? currentChamp = _cache.Get<ValhallaChampionDocument>(champKey);
                    ValhallaHypothesisDocument? currentHyp = _cache.Get<ValhallaHypothesisDocument>(hypKey);
                    ValhallaCandidateDocument? currentCand = _cache.Get<ValhallaCandidateDocument>(candKey);
                    ValhallaRunSummaryDocument? evalRun = _cache.Get<ValhallaRunSummaryDocument>(runKey);
                    ValhallaRunTelemetryDocument? evalTelemetry = _cache.Get<ValhallaRunTelemetryDocument>(telemetryKey);

                    if (string.IsNullOrWhiteSpace(expectedIncumbentBotId))
                    {
                        if (currentChamp != null)
                        {
                            return false;
                        }
                    }
                    else
                    {
                        if (currentChamp == null || !string.Equals(currentChamp.BotId, expectedIncumbentBotId, StringComparison.Ordinal))
                        {
                            return false;
                        }
                    }

                    if (currentHyp != null)
                    {
                        throw new InvalidOperationException(
                            $"Hypothesis '{hypothesis.HypothesisId}' already exists in ({verseId}, {leagueId}); refusing to overwrite.");
                    }
                    if (hypothesis.Accepted != true)
                    {
                        throw new InvalidOperationException(
                            $"Hypothesis '{hypothesis.HypothesisId}' is not accepted (Accepted={hypothesis.Accepted}); refusing promotion.");
                    }
                    if (!string.Equals(hypothesis.CandidateBotId, nextChampion.BotId, StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException(
                            $"Hypothesis '{hypothesis.HypothesisId}' CandidateBotId '{hypothesis.CandidateBotId}' != nextChampion.BotId '{nextChampion.BotId}'.");
                    }
                    if (!string.Equals(hypothesis.IncumbentBotId, normalizedExpectedIncumbent, StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException(
                            $"Hypothesis '{hypothesis.HypothesisId}' IncumbentBotId '{hypothesis.IncumbentBotId}' != expectedIncumbentBotId '{normalizedExpectedIncumbent}'.");
                    }
                    if (!string.Equals(hypothesis.EvalRunId, nextChampion.EvalRunId, StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException(
                            $"Hypothesis '{hypothesis.HypothesisId}' EvalRunId '{hypothesis.EvalRunId}' != nextChampion.EvalRunId '{nextChampion.EvalRunId}'.");
                    }

                    if (currentCand != null)
                    {
                        SubmissionKind candKind = ValidatePersistedSubmissionKind(currentCand.SourceKind, $"Candidate '{nextChampion.BotId}'");
                        if (!string.Equals(currentCand.SourceSha256, nextChampion.SourceSha256, StringComparison.Ordinal))
                        {
                            throw new InvalidOperationException(
                                $"Candidate '{nextChampion.BotId}' SourceSha256 '{currentCand.SourceSha256}' != nextChampion SourceSha256 '{nextChampion.SourceSha256}'.");
                        }
                        if (!string.Equals(currentCand.ArchitectureId, nextChampion.ArchitectureId, StringComparison.Ordinal) ||
                            !string.Equals(currentCand.StrategyId, nextChampion.StrategyId, StringComparison.Ordinal))
                        {
                            throw new InvalidOperationException(
                                $"Candidate '{nextChampion.BotId}' lineage ({currentCand.ArchitectureId}, {currentCand.StrategyId}) != nextChampion ({nextChampion.ArchitectureId}, {nextChampion.StrategyId}).");
                        }
                        bool isPolicyDsl = candKind == SubmissionKind.PolicyDsl;
                        if (isPolicyDsl && string.IsNullOrWhiteSpace(currentCand.OntologyDigest))
                        {
                            throw new InvalidOperationException(
                                $"Candidate '{nextChampion.BotId}' (PolicyDsl) has empty OntologyDigest; refusing promotion.");
                        }
                        if (isPolicyDsl && string.IsNullOrWhiteSpace(nextChampion.OntologyDigest))
                        {
                            throw new InvalidOperationException(
                                $"ChampionSlot for PolicyDsl candidate '{nextChampion.BotId}' must specify a non-empty OntologyDigest.");
                        }
                        if (!string.IsNullOrWhiteSpace(currentCand.OntologyDigest) &&
                            !string.Equals(currentCand.OntologyDigest, nextChampion.OntologyDigest, StringComparison.Ordinal))
                        {
                            throw new InvalidOperationException(
                                $"Candidate '{nextChampion.BotId}' OntologyDigest '{currentCand.OntologyDigest}' != nextChampion OntologyDigest '{nextChampion.OntologyDigest}'.");
                        }
                    }

                    if (evalRun == null)
                    {
                        throw new InvalidOperationException(
                            $"Referenced EvalRun '{nextChampion.EvalRunId}' does not exist in ({verseId}, {leagueId}); refusing promotion.");
                    }
                    if (!Enum.IsDefined(typeof(BenchmarkTrack), evalRun.Track) ||
                        (BenchmarkTrack)evalRun.Track != BenchmarkTrack.Eval)
                    {
                        throw new InvalidOperationException(
                            $"Referenced run '{nextChampion.EvalRunId}' has track {(BenchmarkTrack)evalRun.Track} (expected BenchmarkTrack.Eval); refusing promotion.");
                    }
                    if (!Enum.IsDefined(typeof(CpuBudgetPolicy), evalRun.CpuPolicy) ||
                        (CpuBudgetPolicy)evalRun.CpuPolicy == CpuBudgetPolicy.Advisory)
                    {
                        throw new InvalidOperationException(
                            $"Referenced EvalRun '{nextChampion.EvalRunId}' has CpuPolicy {(CpuBudgetPolicy)evalRun.CpuPolicy}; refusing promotion from advisory/invalid CPU policy run.");
                    }
                    if (!double.IsFinite(evalRun.CpuBudgetMs) || evalRun.CpuBudgetMs <= 0.0)
                    {
                        throw new InvalidOperationException(
                            $"Referenced EvalRun '{nextChampion.EvalRunId}' has CpuBudgetMs {evalRun.CpuBudgetMs}; refusing promotion from unbounded CPU run.");
                    }
                    if (!string.Equals(evalRun.HostClass, nextChampion.HostClass.ToString(), StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException(
                            $"EvalRun '{nextChampion.EvalRunId}' HostClass '{evalRun.HostClass}' != nextChampion HostClass '{nextChampion.HostClass}'.");
                    }
                    if (evalRun.VerseRev != nextChampion.VerseRev)
                    {
                        throw new InvalidOperationException(
                            $"EvalRun '{nextChampion.EvalRunId}' VerseRev {evalRun.VerseRev} != nextChampion VerseRev {nextChampion.VerseRev}.");
                    }
                    if (!string.Equals(evalRun.CodeRev, nextChampion.CodeRev, StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException(
                            $"EvalRun '{nextChampion.EvalRunId}' CodeRev '{evalRun.CodeRev}' != nextChampion CodeRev '{nextChampion.CodeRev}'.");
                    }
                    if (!string.Equals(evalRun.CatalogRev, nextChampion.CatalogRev, StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException(
                            $"EvalRun '{nextChampion.EvalRunId}' CatalogRev '{evalRun.CatalogRev}' != nextChampion CatalogRev '{nextChampion.CatalogRev}'.");
                    }
                    if (evalRun.FixtureCount <= 0)
                    {
                        throw new InvalidOperationException(
                            $"EvalRun '{nextChampion.EvalRunId}' has FixtureCount={evalRun.FixtureCount} (must be > 0); refusing promotion.");
                    }
                    if (evalTelemetry == null || evalTelemetry.Fixtures.Count == 0 || evalTelemetry.Fixtures.Count != evalRun.FixtureCount)
                    {
                        throw new InvalidOperationException(
                            $"EvalRun '{nextChampion.EvalRunId}' is missing matching run telemetry ({evalTelemetry?.Fixtures.Count ?? 0} fixtures vs FixtureCount={evalRun.FixtureCount}); refusing promotion.");
                    }
                    if (currentChamp != null)
                    {
                        if (!string.Equals(evalRun.HostClass, currentChamp.HostClass, StringComparison.Ordinal))
                        {
                            throw new InvalidOperationException(
                                $"EvalRun '{nextChampion.EvalRunId}' HostClass '{evalRun.HostClass}' != currentChamp HostClass '{currentChamp.HostClass}'.");
                        }
                        if (!string.IsNullOrEmpty(currentChamp.EvalRunId))
                        {
                            if (evalRun.VerseRev != currentChamp.VerseRev)
                            {
                                throw new InvalidOperationException(
                                    $"EvalRun '{nextChampion.EvalRunId}' VerseRev {evalRun.VerseRev} != currentChamp VerseRev {currentChamp.VerseRev}.");
                            }
                            if (!string.Equals(evalRun.CodeRev, currentChamp.CodeRev, StringComparison.Ordinal))
                            {
                                throw new InvalidOperationException(
                                    $"EvalRun '{nextChampion.EvalRunId}' CodeRev '{evalRun.CodeRev}' != currentChamp CodeRev '{currentChamp.CodeRev}'.");
                            }
                            if (!string.Equals(evalRun.CatalogRev, currentChamp.CatalogRev, StringComparison.Ordinal))
                            {
                                throw new InvalidOperationException(
                                    $"EvalRun '{nextChampion.EvalRunId}' CatalogRev '{evalRun.CatalogRev}' != currentChamp CatalogRev '{currentChamp.CatalogRev}'.");
                            }
                            if (!string.Equals(evalRun.OntologyDigest, currentChamp.OntologyDigest, StringComparison.Ordinal))
                            {
                                throw new InvalidOperationException(
                                    $"EvalRun '{nextChampion.EvalRunId}' OntologyDigest '{evalRun.OntologyDigest}' != currentChamp OntologyDigest '{currentChamp.OntologyDigest}'.");
                            }
                        }
                    }

                    ValhallaLeaderboardEntryDto? evalEntry = null;
                    int evalMatchCount = 0;
                    ValhallaLeaderboardEntryDto? incumbentEvalEntry = null;
                    int incMatchCount = 0;
                    for (int i = 0; i < evalRun.Leaderboard.Count; i++)
                    {
                        ValhallaLeaderboardEntryDto row = evalRun.Leaderboard[i];
                        if (string.Equals(row.BotId, nextChampion.BotId, StringComparison.Ordinal))
                        {
                            evalEntry = row;
                            evalMatchCount++;
                        }
                        if (normalizedExpectedIncumbent != null &&
                            string.Equals(row.BotId, normalizedExpectedIncumbent, StringComparison.Ordinal))
                        {
                            incumbentEvalEntry = row;
                            incMatchCount++;
                        }
                    }
                    if (evalMatchCount == 0 || evalEntry == null)
                    {
                        throw new InvalidOperationException(
                            $"Candidate '{nextChampion.BotId}' is not present in EvalRun '{nextChampion.EvalRunId}'; refusing promotion.");
                    }
                    if (evalMatchCount > 1)
                    {
                        throw new InvalidOperationException(
                            $"EvalRun '{nextChampion.EvalRunId}' contains duplicate Leaderboard entries for '{nextChampion.BotId}'; refusing promotion.");
                    }
                    if (normalizedExpectedIncumbent != null)
                    {
                        if (incMatchCount == 0 || incumbentEvalEntry == null)
                        {
                            throw new InvalidOperationException(
                                $"Expected incumbent '{normalizedExpectedIncumbent}' did not participate in EvalRun '{nextChampion.EvalRunId}'; refusing promotion.");
                        }
                        if (incMatchCount > 1)
                        {
                            throw new InvalidOperationException(
                                $"EvalRun '{nextChampion.EvalRunId}' contains duplicate Leaderboard entries for incumbent '{normalizedExpectedIncumbent}'; refusing promotion.");
                        }
                    }
                    if (!string.Equals(evalEntry.ArchitectureId, nextChampion.ArchitectureId, StringComparison.Ordinal) ||
                        !string.Equals(evalEntry.StrategyId, nextChampion.StrategyId, StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException(
                            $"EvalRun '{nextChampion.EvalRunId}' entry '{nextChampion.BotId}' lineage ({evalEntry.ArchitectureId}, {evalEntry.StrategyId}) != nextChampion ({nextChampion.ArchitectureId}, {nextChampion.StrategyId}).");
                    }
                    if (!string.Equals(evalEntry.SourceSha256, nextChampion.SourceSha256, StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException(
                            $"EvalRun '{nextChampion.EvalRunId}' entry '{nextChampion.BotId}' SourceSha256 '{evalEntry.SourceSha256}' != nextChampion SourceSha256 '{nextChampion.SourceSha256}'.");
                    }
                    if (!Enum.IsDefined(typeof(CompetitorStatus), evalEntry.Status) ||
                        (CompetitorStatus)evalEntry.Status != CompetitorStatus.Ok)
                    {
                        throw new InvalidOperationException(
                            $"EvalRun '{nextChampion.EvalRunId}' entry '{nextChampion.BotId}' has status {(CompetitorStatus)evalEntry.Status} (expected Ok); refusing promotion.");
                    }
                    if (evalEntry.Matches <= 0 || evalEntry.Disqualified != 0 || evalEntry.Faulted != 0 || evalEntry.DecisionCalls <= 0)
                    {
                        throw new InvalidOperationException(
                            $"EvalRun '{nextChampion.EvalRunId}' entry '{nextChampion.BotId}' has invalid match telemetry (Matches={evalEntry.Matches}, Disqualified={evalEntry.Disqualified}, Faulted={evalEntry.Faulted}, DecisionCalls={evalEntry.DecisionCalls}); refusing promotion.");
                    }
                    SubmissionKind evalKind = ValidatePersistedSubmissionKind(evalEntry.SourceKind, $"EvalRun '{nextChampion.EvalRunId}' entry '{nextChampion.BotId}'");
                    if (currentCand != null && currentCand.SourceKind != (int)evalKind)
                    {
                        throw new InvalidOperationException(
                            $"Candidate '{nextChampion.BotId}' SourceKind {(SubmissionKind)currentCand.SourceKind} != EvalRun '{nextChampion.EvalRunId}' SourceKind {evalKind}.");
                    }
                    if (!double.IsFinite(evalEntry.ConservativeScore) || !double.IsFinite(evalEntry.Elo) ||
                        !double.IsFinite(evalEntry.Mu) || !double.IsFinite(evalEntry.Sigma) || evalEntry.Sigma <= 0.0)
                    {
                        throw new InvalidOperationException(
                            $"EvalRun '{nextChampion.EvalRunId}' entry '{nextChampion.BotId}' has invalid OpenSkill/Elo ratings; refusing promotion.");
                    }
                    if (Math.Abs(nextChampion.ConservativeScore - evalEntry.ConservativeScore) > 1e-6 ||
                        Math.Abs(nextChampion.Elo - evalEntry.Elo) > 1e-6 ||
                        Math.Abs(nextChampion.Mu - evalEntry.Mu) > 1e-6 ||
                        Math.Abs(nextChampion.Sigma - evalEntry.Sigma) > 1e-6)
                    {
                        throw new InvalidOperationException(
                            $"nextChampion ratings (ConservativeScore={nextChampion.ConservativeScore}, Elo={nextChampion.Elo}, Mu={nextChampion.Mu}, Sigma={nextChampion.Sigma}) " +
                            $"do not match EvalRun '{nextChampion.EvalRunId}' entry '{nextChampion.BotId}' ratings (ConservativeScore={evalEntry.ConservativeScore}, Elo={evalEntry.Elo}, Mu={evalEntry.Mu}, Sigma={evalEntry.Sigma}).");
                    }
                    if (incumbentEvalEntry != null)
                    {
                        if (currentChamp != null)
                        {
                            if (!string.Equals(incumbentEvalEntry.SourceSha256, currentChamp.SourceSha256, StringComparison.Ordinal))
                            {
                                throw new InvalidOperationException(
                                    $"EvalRun '{nextChampion.EvalRunId}' incumbent '{currentChamp.BotId}' SourceSha256 '{incumbentEvalEntry.SourceSha256}' != currentChamp SourceSha256 '{currentChamp.SourceSha256}'.");
                            }
                            if (!string.Equals(incumbentEvalEntry.ArchitectureId, currentChamp.ArchitectureId, StringComparison.Ordinal) ||
                                !string.Equals(incumbentEvalEntry.StrategyId, currentChamp.StrategyId, StringComparison.Ordinal))
                            {
                                throw new InvalidOperationException(
                                    $"EvalRun '{nextChampion.EvalRunId}' incumbent '{currentChamp.BotId}' lineage ({incumbentEvalEntry.ArchitectureId}, {incumbentEvalEntry.StrategyId}) != currentChamp ({currentChamp.ArchitectureId}, {currentChamp.StrategyId}).");
                            }
                            if (!Enum.IsDefined(typeof(CompetitorStatus), incumbentEvalEntry.Status) ||
                                (CompetitorStatus)incumbentEvalEntry.Status != CompetitorStatus.Ok)
                            {
                                throw new InvalidOperationException(
                                    $"EvalRun '{nextChampion.EvalRunId}' incumbent '{currentChamp.BotId}' has status {(CompetitorStatus)incumbentEvalEntry.Status} (expected Ok); refusing promotion.");
                            }
                            SubmissionKind incKind = ValidatePersistedSubmissionKind(incumbentEvalEntry.SourceKind, $"EvalRun '{nextChampion.EvalRunId}' incumbent '{currentChamp.BotId}'");
                            if (incKind == SubmissionKind.PolicyDsl && string.IsNullOrWhiteSpace(incumbentEvalEntry.OntologyDigest))
                            {
                                throw new InvalidOperationException(
                                    $"EvalRun '{nextChampion.EvalRunId}' incumbent '{currentChamp.BotId}' (PolicyDsl) has empty OntologyDigest.");
                            }
                            if (!string.IsNullOrWhiteSpace(incumbentEvalEntry.OntologyDigest) &&
                                !string.Equals(incumbentEvalEntry.OntologyDigest, evalRun.OntologyDigest, StringComparison.Ordinal))
                            {
                                throw new InvalidOperationException(
                                    $"EvalRun '{nextChampion.EvalRunId}' incumbent '{currentChamp.BotId}' OntologyDigest '{incumbentEvalEntry.OntologyDigest}' != run OntologyDigest '{evalRun.OntologyDigest}'.");
                            }
                            if (incumbentEvalEntry.Matches <= 0 || incumbentEvalEntry.Disqualified != 0 || incumbentEvalEntry.Faulted != 0)
                            {
                                throw new InvalidOperationException(
                                    $"EvalRun '{nextChampion.EvalRunId}' incumbent '{currentChamp.BotId}' has invalid match telemetry (Matches={incumbentEvalEntry.Matches}, Disqualified={incumbentEvalEntry.Disqualified}, Faulted={incumbentEvalEntry.Faulted}); refusing promotion.");
                            }
                            if (!double.IsFinite(incumbentEvalEntry.ConservativeScore) || !double.IsFinite(incumbentEvalEntry.Elo) ||
                                !double.IsFinite(incumbentEvalEntry.Mu) || !double.IsFinite(incumbentEvalEntry.Sigma) || incumbentEvalEntry.Sigma <= 0.0 ||
                                Math.Abs(incumbentEvalEntry.ConservativeScore - (incumbentEvalEntry.Mu - 3.0 * incumbentEvalEntry.Sigma)) > 1e-6)
                            {
                                throw new InvalidOperationException(
                                    $"EvalRun '{nextChampion.EvalRunId}' incumbent '{currentChamp.BotId}' has invalid OpenSkill/Elo ratings; refusing promotion.");
                            }
                        }
                        if (!double.IsFinite(incumbentEvalEntry.ConservativeScore))
                        {
                            throw new InvalidOperationException(
                                $"EvalRun '{nextChampion.EvalRunId}' incumbent '{normalizedExpectedIncumbent}' has non-finite ConservativeScore; refusing promotion.");
                        }
                        if (evalEntry.ConservativeScore < incumbentEvalEntry.ConservativeScore)
                        {
                            throw new InvalidOperationException(
                                $"Candidate '{nextChampion.BotId}' ConservativeScore ({evalEntry.ConservativeScore}) < incumbent '{normalizedExpectedIncumbent}' ConservativeScore ({incumbentEvalEntry.ConservativeScore}) in EvalRun '{nextChampion.EvalRunId}'.");
                        }
                    }
                    if (evalKind == SubmissionKind.PolicyDsl)
                    {
                        if (string.IsNullOrWhiteSpace(evalRun.OntologyDigest))
                        {
                            throw new InvalidOperationException(
                                $"EvalRun '{nextChampion.EvalRunId}' has empty OntologyDigest for PolicyDsl candidate '{nextChampion.BotId}'.");
                        }
                        if (string.IsNullOrWhiteSpace(nextChampion.OntologyDigest))
                        {
                            throw new InvalidOperationException(
                                $"ChampionSlot for PolicyDsl candidate '{nextChampion.BotId}' must specify a non-empty OntologyDigest.");
                        }
                        if (string.IsNullOrWhiteSpace(evalEntry.OntologyDigest))
                        {
                            throw new InvalidOperationException(
                                $"EvalRun '{nextChampion.EvalRunId}' entry '{nextChampion.BotId}' (PolicyDsl) has empty OntologyDigest.");
                        }
                    }
                    if (!string.Equals(evalRun.OntologyDigest, nextChampion.OntologyDigest, StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException(
                            $"EvalRun '{nextChampion.EvalRunId}' OntologyDigest '{evalRun.OntologyDigest}' != nextChampion OntologyDigest '{nextChampion.OntologyDigest}'.");
                    }
                    if (!string.IsNullOrWhiteSpace(evalEntry.OntologyDigest) &&
                        !string.Equals(evalEntry.OntologyDigest, evalRun.OntologyDigest, StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException(
                            $"EvalRun '{nextChampion.EvalRunId}' entry '{nextChampion.BotId}' OntologyDigest '{evalEntry.OntologyDigest}' != run OntologyDigest '{evalRun.OntologyDigest}'.");
                    }
                    if (currentCand != null &&
                        !string.IsNullOrWhiteSpace(currentCand.OntologyDigest) &&
                        !string.Equals(currentCand.OntologyDigest, evalRun.OntologyDigest, StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException(
                            $"Candidate '{nextChampion.BotId}' OntologyDigest '{currentCand.OntologyDigest}' != EvalRun '{nextChampion.EvalRunId}' OntologyDigest '{evalRun.OntologyDigest}'.");
                    }

                    List<ValhallaChampionHistoryDto> mergedHistory = MergeChampionHistory(currentChamp, nextChampion);
                    ValhallaChampionDocument nextDoc = MapChampionToDoc(nextChampion, mergedHistory);
                    ValhallaHypothesisDocument hypDoc = MapHypothesisToDoc(hypothesis);

                    bool committed;
                    try
                    {
                        committed = _cache.Commit(batch =>
                        {
                            batch.Expect(champKey, currentChamp);
                            batch.Expect(hypKey, currentHyp);
                            batch.Expect(candKey, currentCand);
                            batch.Expect(runKey, evalRun);
                            batch.Expect(telemetryKey, evalTelemetry);
                            batch.Upsert(nextDoc, new CultRecordHandle<ValhallaChampionDocument>(champKey));
                            batch.Upsert(hypDoc, new CultRecordHandle<ValhallaHypothesisDocument>(hypKey));
                        });
                    }
                    catch (CultWriteConflictException conflict) when (conflict.InnerException == null)
                    {
                        committed = false;
                    }

                    if (committed)
                    {
                        return true;
                    }

                    _cache.PullAllBackingStoresAsync().GetAwaiter().GetResult();
                }

                throw new InvalidOperationException(
                    $"TryPromoteChampion on '{champKey.Value}' failed after {MaxCommitAttempts} attempts.");
            }
        }

        /// <inheritdoc />
        public bool RefreshIncumbentRating(
            string verseId,
            string leagueId,
            string architectureId,
            string strategyId,
            string expectedBotId,
            double conservativeScore,
            double elo,
            double mu,
            double sigma)
        {
            RequireScope(verseId, leagueId);
            if (string.IsNullOrWhiteSpace(architectureId)) throw new ArgumentException("ArchitectureId cannot be null or whitespace.", nameof(architectureId));
            if (string.IsNullOrWhiteSpace(strategyId)) throw new ArgumentException("StrategyId cannot be null or whitespace.", nameof(strategyId));
            if (string.IsNullOrWhiteSpace(expectedBotId)) throw new ArgumentException("ExpectedBotId cannot be null or whitespace.", nameof(expectedBotId));
            if (!double.IsFinite(conservativeScore) || !double.IsFinite(elo) || !double.IsFinite(mu) || !double.IsFinite(sigma) || sigma <= 0.0)
            {
                throw new ArgumentOutOfRangeException(nameof(sigma), "Rating values must be finite with positive sigma.");
            }
            if (Math.Abs(conservativeScore - (mu - 3.0 * sigma)) > 1e-6)
            {
                throw new ArgumentException(
                    $"ConservativeScore ({conservativeScore}) must match Mu - 3 * Sigma ({mu - 3.0 * sigma}).",
                    nameof(conservativeScore));
            }
            ThrowIfReadOnly();

            var key = new CultRecordKey(ValhallaKeyEncoding.ChampionKey(verseId, leagueId, architectureId, strategyId));
            lock (_commitLock)
            {
                bool matched = false;
                CultUpdateResult<ValhallaChampionDocument> result = _cache.Update<ValhallaChampionDocument>(
                    key,
                    existing =>
                    {
                        if (existing == null || !string.Equals(existing.BotId, expectedBotId, StringComparison.Ordinal))
                        {
                            matched = false;
                            return null;
                        }
                        matched = true;
                        return new ValhallaChampionDocument
                        {
                            VerseId = existing.VerseId,
                            LeagueId = existing.LeagueId,
                            ArchitectureId = existing.ArchitectureId,
                            StrategyId = existing.StrategyId,
                            BotId = existing.BotId,
                            HostClass = existing.HostClass,
                            VerseRev = existing.VerseRev,
                            CodeRev = existing.CodeRev,
                            CatalogRev = existing.CatalogRev,
                            OntologyDigest = existing.OntologyDigest,
                            SourceSha256 = existing.SourceSha256,
                            PromotedUtcTicks = existing.PromotedUtcTicks,
                            PromotedOffsetMinutes = existing.PromotedOffsetMinutes,
                            EvalRunId = existing.EvalRunId,
                            ConservativeScore = conservativeScore,
                            Elo = elo,
                            Mu = mu,
                            Sigma = sigma,
                            History = CloneHistoryDtos(existing.History)
                        };
                    },
                    maxAttempts: MaxCommitAttempts);

                if (result.Outcome == CultUpdateOutcome.LostRace)
                {
                    throw new InvalidOperationException($"RefreshIncumbentRating lost race on '{key.Value}' after {MaxCommitAttempts} attempts.");
                }
                return result.Outcome == CultUpdateOutcome.Updated && matched;
            }
        }

        /// <inheritdoc />
        public void SaveCandidate(BotCandidateSpec candidate)
        {
            if (candidate == null) throw new ArgumentNullException(nameof(candidate));
            ThrowIfReadOnly();

            var key = new CultRecordKey(ValhallaKeyEncoding.CandidateKey(candidate.VerseId, candidate.LeagueId, candidate.BotId));
            ValhallaCandidateDocument nextDoc = MapCandidateToDoc(candidate);
            lock (_commitLock)
            {
                CultUpdateResult<ValhallaCandidateDocument> result = _cache.Update<ValhallaCandidateDocument>(
                    key,
                    existing =>
                    {
                        if (existing != null)
                        {
                            if (CandidateContentEquals(existing, nextDoc))
                            {
                                return null;
                            }
                            throw new InvalidOperationException(
                                $"Candidate '{candidate.BotId}' already exists in ({candidate.VerseId}, {candidate.LeagueId}) with different content; refusing to overwrite.");
                        }
                        return nextDoc;
                    },
                    maxAttempts: MaxCommitAttempts);

                if (result.Outcome == CultUpdateOutcome.LostRace)
                {
                    throw new InvalidOperationException($"SaveCandidate lost race on '{key.Value}' after {MaxCommitAttempts} attempts.");
                }
            }
        }

        /// <inheritdoc />
        public BotCandidateSpec? GetCandidate(string verseId, string leagueId, string botId)
        {
            RequireScope(verseId, leagueId);
            if (string.IsNullOrWhiteSpace(botId)) throw new ArgumentException("BotId cannot be null or whitespace.", nameof(botId));

            var key = new CultRecordKey(ValhallaKeyEncoding.CandidateKey(verseId, leagueId, botId));
            ValhallaCandidateDocument? doc = _cache.Get<ValhallaCandidateDocument>(key);
            return doc == null ? null : MapDocToCandidate(doc);
        }

        /// <inheritdoc />
        public IReadOnlyList<BotCandidateSpec> ListCandidates(string verseId, string leagueId)
        {
            RequireScope(verseId, leagueId);
            return _cache.GetAll<ValhallaCandidateDocument>()
                .Where(d => string.Equals(d.VerseId, verseId, StringComparison.Ordinal) &&
                            string.Equals(d.LeagueId, leagueId, StringComparison.Ordinal))
                .OrderBy(d => d.BotId, StringComparer.Ordinal)
                .Select(MapDocToCandidate)
                .ToArray();
        }

        /// <inheritdoc />
        public void AppendHypothesis(HypothesisRecord hypothesis)
        {
            if (hypothesis == null) throw new ArgumentNullException(nameof(hypothesis));
            ThrowIfReadOnly();

            var key = new CultRecordKey(ValhallaKeyEncoding.HypothesisKey(hypothesis.VerseId, hypothesis.LeagueId, hypothesis.HypothesisId));
            ValhallaHypothesisDocument nextDoc = MapHypothesisToDoc(hypothesis);
            lock (_commitLock)
            {
                CultUpdateResult<ValhallaHypothesisDocument> result = _cache.Update<ValhallaHypothesisDocument>(
                    key,
                    existing =>
                    {
                        if (existing != null)
                        {
                            if (HypothesisContentEquals(existing, nextDoc))
                            {
                                return null;
                            }
                            throw new InvalidOperationException(
                                $"Hypothesis '{hypothesis.HypothesisId}' already exists in ({hypothesis.VerseId}, {hypothesis.LeagueId}) with different content; refusing to overwrite.");
                        }
                        return nextDoc;
                    },
                    maxAttempts: MaxCommitAttempts);

                if (result.Outcome == CultUpdateOutcome.LostRace)
                {
                    throw new InvalidOperationException($"AppendHypothesis lost race on '{key.Value}' after {MaxCommitAttempts} attempts.");
                }
            }
        }

        /// <inheritdoc />
        public IReadOnlyList<HypothesisRecord> ListHypotheses(string verseId, string leagueId)
        {
            RequireScope(verseId, leagueId);
            return _cache.GetAll<ValhallaHypothesisDocument>()
                .Where(d => string.Equals(d.VerseId, verseId, StringComparison.Ordinal) &&
                            string.Equals(d.LeagueId, leagueId, StringComparison.Ordinal))
                .OrderBy(d => d.CreatedUtcTicks)
                .ThenBy(d => d.HypothesisId, StringComparer.Ordinal)
                .Select(MapDocToHypothesis)
                .ToArray();
        }

        /// <inheritdoc />
        public void SaveRun(BenchmarkRunResult result)
        {
            if (result == null) throw new ArgumentNullException(nameof(result));
            ThrowIfReadOnly();

            BenchmarkRunMetadata m = result.Metadata;
            var summaryKey = new CultRecordKey(ValhallaKeyEncoding.RunSummaryKey(m.VerseId, m.LeagueId, m.RunId));
            var telemetryKey = new CultRecordKey(ValhallaKeyEncoding.RunTelemetryKey(m.VerseId, m.LeagueId, m.RunId));

            var inlineReplays = new List<(CultRecordKey Key, ValhallaReplayDocument Doc)>();
            for (int i = 0; i < result.Fixtures.Count; i++)
            {
                MatchFixtureResult fx = result.Fixtures[i];
                if (fx.Replay != null)
                {
                    if (!string.Equals(fx.Replay.VerseId, m.VerseId, StringComparison.Ordinal) ||
                        !string.Equals(fx.Replay.LeagueId, m.LeagueId, StringComparison.Ordinal))
                    {
                        throw new ArgumentException(
                            $"Fixture {fx.Fixture.FixtureIndex} replay VerseId/LeagueId does not match run scope.",
                            nameof(result));
                    }
                    var rKey = new CultRecordKey(ValhallaKeyEncoding.ReplayKey(m.VerseId, m.LeagueId, m.RunId, fx.Fixture.FixtureIndex));
                    inlineReplays.Add((rKey, MapReplayToDoc(m.VerseId, m.LeagueId, m.RunId, fx.Fixture.FixtureIndex, fx.Replay)));
                }
            }

            ValhallaRunSummaryDocument summaryDoc = MapRunSummaryToDoc(result);
            ValhallaRunTelemetryDocument telemetryDoc = MapRunTelemetryToDoc(result);

            lock (_commitLock)
            {
                _cache.PullAllBackingStoresAsync().GetAwaiter().GetResult();

                for (int attempt = 1; attempt <= MaxCommitAttempts; attempt++)
                {
                    ValhallaRunSummaryDocument? curSummary = _cache.Get<ValhallaRunSummaryDocument>(summaryKey);
                    ValhallaRunTelemetryDocument? curTelemetry = _cache.Get<ValhallaRunTelemetryDocument>(telemetryKey);

                    if (curSummary != null || curTelemetry != null)
                    {
                        throw new InvalidOperationException(
                            $"Run '{m.RunId}' already exists in ({m.VerseId}, {m.LeagueId}); refusing to overwrite.");
                    }

                    var curReplays = new ValhallaReplayDocument?[inlineReplays.Count];
                    for (int i = 0; i < inlineReplays.Count; i++)
                    {
                        curReplays[i] = _cache.Get<ValhallaReplayDocument>(inlineReplays[i].Key);
                        if (curReplays[i] != null)
                        {
                            throw new InvalidOperationException(
                                $"Replay conflict for key '{inlineReplays[i].Key.Value}'; rejecting entire SaveRun batch.");
                        }
                    }

                    bool committed;
                    try
                    {
                        committed = _cache.Commit(batch =>
                        {
                            batch.Expect(summaryKey, curSummary);
                            batch.Expect(telemetryKey, curTelemetry);
                            for (int i = 0; i < inlineReplays.Count; i++)
                            {
                                batch.Expect(inlineReplays[i].Key, curReplays[i]);
                            }

                            batch.Upsert(summaryDoc, new CultRecordHandle<ValhallaRunSummaryDocument>(summaryKey));
                            batch.Upsert(telemetryDoc, new CultRecordHandle<ValhallaRunTelemetryDocument>(telemetryKey));
                            for (int i = 0; i < inlineReplays.Count; i++)
                            {
                                batch.Upsert(inlineReplays[i].Doc, new CultRecordHandle<ValhallaReplayDocument>(inlineReplays[i].Key));
                            }
                        });
                    }
                    catch (CultWriteConflictException conflict) when (conflict.InnerException == null)
                    {
                        committed = false;
                    }

                    if (committed)
                    {
                        return;
                    }

                    _cache.PullAllBackingStoresAsync().GetAwaiter().GetResult();
                }

                throw new InvalidOperationException($"SaveRun '{m.RunId}' failed after {MaxCommitAttempts} attempts.");
            }
        }

        /// <inheritdoc />
        public BenchmarkRunResult? GetRun(string verseId, string leagueId, string runId, bool includeReplays = false)
        {
            RequireScope(verseId, leagueId);
            if (string.IsNullOrWhiteSpace(runId)) throw new ArgumentException("RunId cannot be null or whitespace.", nameof(runId));

            var summaryKey = new CultRecordKey(ValhallaKeyEncoding.RunSummaryKey(verseId, leagueId, runId));
            var telemetryKey = new CultRecordKey(ValhallaKeyEncoding.RunTelemetryKey(verseId, leagueId, runId));

            ValhallaRunSummaryDocument? summary = _cache.Get<ValhallaRunSummaryDocument>(summaryKey);
            ValhallaRunTelemetryDocument? telemetry = _cache.Get<ValhallaRunTelemetryDocument>(telemetryKey);
            if (summary == null || telemetry == null)
            {
                return null;
            }

            BenchmarkRunMetadata meta = MapDocToRunMetadata(summary);
            var leaderboard = summary.Leaderboard
                .Select(MapDocToLeaderboardEntry)
                .ToArray();

            var hashes = new Dictionary<string, string>(summary.SubmissionHashes.Count, StringComparer.Ordinal);
            for (int i = 0; i < summary.SubmissionHashes.Count; i++)
            {
                ValhallaStringHashEntryDto h = summary.SubmissionHashes[i];
                hashes[h.BotId] = h.Sha256;
            }

            var warnings = summary.Warnings
                .OrderBy(w => w.Index)
                .Select(w => w.Message)
                .ToArray();

            var fixtures = new MatchFixtureResult[telemetry.Fixtures.Count];
            for (int i = 0; i < telemetry.Fixtures.Count; i++)
            {
                ValhallaFixtureDto fDto = telemetry.Fixtures[i];
                ValhallaFixtureSlotDto[] orderedSlots = fDto.SideResults
                    .OrderBy(slot => slot.SideId)
                    .ToArray();
                var sideBotIds = new string[orderedSlots.Length];
                var sideSpecs = new SideSpec[orderedSlots.Length];
                var sideResults = new SideMatchResult[orderedSlots.Length];

                for (int s = 0; s < orderedSlots.Length; s++)
                {
                    ValhallaFixtureSlotDto slotDto = orderedSlots[s];
                    sideBotIds[s] = slotDto.BotId;
                    sideSpecs[s] = new SideSpec(slotDto.RoleId, slotDto.UnitCount);

                    var metrics = new Dictionary<string, double>(slotDto.Metrics.Count, StringComparer.Ordinal);
                    for (int mk = 0; mk < slotDto.Metrics.Count; mk++)
                    {
                        ValhallaMetricEntryDto mEntry = slotDto.Metrics[mk];
                        metrics[mEntry.Key] = mEntry.Value;
                    }

                    sideResults[s] = new SideMatchResult(
                        sideId: slotDto.SideId,
                        roleId: slotDto.RoleId,
                        unitCount: slotDto.UnitCount,
                        botId: slotDto.BotId,
                        rank: slotDto.Rank,
                        disqualified: slotDto.Disqualified,
                        faulted: slotDto.Faulted,
                        faultMessage: slotDto.FaultMessage,
                        decisionStopwatchTicks: slotDto.DecisionStopwatchTicks,
                        decisionCalls: slotDto.DecisionCalls,
                        maxDecisionMs: slotDto.MaxDecisionMs,
                        metrics: metrics,
                        postWarmupDecisionStopwatchTicks: slotDto.PostWarmupDecisionStopwatchTicks ?? slotDto.DecisionStopwatchTicks,
                        postWarmupDecisionCalls: slotDto.PostWarmupDecisionCalls ?? slotDto.DecisionCalls);
                }

                var fixture = new MatchFixture(
                    fDto.FixtureIndex,
                    fDto.ScenarioId,
                    fDto.Seed,
                    fDto.VariantTag,
                    sideSpecs,
                    sideBotIds);

                ValhallaReplayEnvelope? replay = includeReplays
                    ? GetReplay(verseId, leagueId, runId, fDto.FixtureIndex)
                    : null;

                fixtures[i] = new MatchFixtureResult(
                    fixture: fixture,
                    endReason: (MatchEndReason)fDto.EndReason,
                    simTime: fDto.SimTime,
                    tickCount: fDto.TickCount,
                    finalDigest: fDto.FinalDigest,
                    faultMessage: fDto.FaultMessage,
                    sideResults: sideResults,
                    replay: replay);
            }

            return new BenchmarkRunResult(meta, leaderboard, fixtures, hashes, warnings);
        }

        /// <inheritdoc />
        public IReadOnlyList<BenchmarkRunMetadata> ListRunSummaries(string verseId, string leagueId)
        {
            RequireScope(verseId, leagueId);
            return _cache.GetAll<ValhallaRunSummaryDocument>()
                .Where(d => string.Equals(d.VerseId, verseId, StringComparison.Ordinal) &&
                            string.Equals(d.LeagueId, leagueId, StringComparison.Ordinal))
                .OrderBy(d => d.TimestampUtcTicks)
                .ThenBy(d => d.RunId, StringComparer.Ordinal)
                .Select(MapDocToRunMetadata)
                .ToArray();
        }

        /// <inheritdoc />
        public void SaveReplay(string verseId, string leagueId, string runId, int fixtureIndex, ValhallaReplayEnvelope replay)
        {
            RequireScope(verseId, leagueId);
            if (string.IsNullOrWhiteSpace(runId)) throw new ArgumentException("RunId cannot be null or whitespace.", nameof(runId));
            if (fixtureIndex < 0) throw new ArgumentOutOfRangeException(nameof(fixtureIndex));
            if (replay == null) throw new ArgumentNullException(nameof(replay));
            if (!string.Equals(replay.VerseId, verseId, StringComparison.Ordinal) ||
                !string.Equals(replay.LeagueId, leagueId, StringComparison.Ordinal))
            {
                throw new ArgumentException("Replay VerseId/LeagueId does not match target scope.", nameof(replay));
            }
            ThrowIfReadOnly();

            var key = new CultRecordKey(ValhallaKeyEncoding.ReplayKey(verseId, leagueId, runId, fixtureIndex));
            ValhallaReplayDocument nextDoc = MapReplayToDoc(verseId, leagueId, runId, fixtureIndex, replay);
            lock (_commitLock)
            {
                CultUpdateResult<ValhallaReplayDocument> result = _cache.Update<ValhallaReplayDocument>(
                    key,
                    existing =>
                    {
                        if (existing != null)
                        {
                            if (ReplayContentEquals(existing, nextDoc))
                            {
                                return null;
                            }
                            throw new InvalidOperationException(
                                $"Replay for run '{runId}' fixture {fixtureIndex} already exists in ({verseId}, {leagueId}) with different content; refusing to overwrite.");
                        }
                        return nextDoc;
                    },
                    maxAttempts: MaxCommitAttempts);

                if (result.Outcome == CultUpdateOutcome.LostRace)
                {
                    throw new InvalidOperationException($"SaveReplay lost race on '{key.Value}' after {MaxCommitAttempts} attempts.");
                }
            }
        }

        /// <inheritdoc />
        public ValhallaReplayEnvelope? GetReplay(string verseId, string leagueId, string runId, int fixtureIndex)
        {
            RequireScope(verseId, leagueId);
            if (string.IsNullOrWhiteSpace(runId)) throw new ArgumentException("RunId cannot be null or whitespace.", nameof(runId));
            if (fixtureIndex < 0) throw new ArgumentOutOfRangeException(nameof(fixtureIndex));

            var key = new CultRecordKey(ValhallaKeyEncoding.ReplayKey(verseId, leagueId, runId, fixtureIndex));
            ValhallaReplayDocument? doc = _cache.Get<ValhallaReplayDocument>(key);
            return doc == null ? null : ValhallaReplayEnvelope.Read(doc.EnvelopeBytes);
        }

        /// <inheritdoc />
        public IReadOnlyList<int> ListReplayFixtures(string verseId, string leagueId, string runId)
        {
            RequireScope(verseId, leagueId);
            if (string.IsNullOrWhiteSpace(runId)) throw new ArgumentException("RunId cannot be null or whitespace.", nameof(runId));

            return _cache.GetAll<ValhallaReplayDocument>()
                .Where(d => string.Equals(d.VerseId, verseId, StringComparison.Ordinal) &&
                            string.Equals(d.LeagueId, leagueId, StringComparison.Ordinal) &&
                            string.Equals(d.RunId, runId, StringComparison.Ordinal))
                .Select(d => d.FixtureIndex)
                .Distinct()
                .OrderBy(idx => idx)
                .ToArray();
        }

        /// <inheritdoc />
        public void SaveSubmission(BenchmarkSubmissionReport report)
        {
            if (report == null) throw new ArgumentNullException(nameof(report));
            ThrowIfReadOnly();

            var key = new CultRecordKey(ValhallaKeyEncoding.SubmissionKey(report.VerseId, report.LeagueId, report.SubmissionId));
            ValhallaSubmissionDocument nextDoc = MapSubmissionToDoc(report);
            lock (_commitLock)
            {
                CultUpdateResult<ValhallaSubmissionDocument> result = _cache.Update<ValhallaSubmissionDocument>(
                    key,
                    existing =>
                    {
                        if (existing != null)
                        {
                            if (SubmissionContentEquals(existing, nextDoc))
                            {
                                return null;
                            }
                            throw new InvalidOperationException(
                                $"Submission '{report.SubmissionId}' already exists in ({report.VerseId}, {report.LeagueId}) with different content; refusing to overwrite.");
                        }
                        return nextDoc;
                    },
                    maxAttempts: MaxCommitAttempts);

                if (result.Outcome == CultUpdateOutcome.LostRace)
                {
                    throw new InvalidOperationException($"SaveSubmission lost race on '{key.Value}' after {MaxCommitAttempts} attempts.");
                }
            }
        }

        /// <inheritdoc />
        public BenchmarkSubmissionReport? GetSubmission(string verseId, string leagueId, string submissionId)
        {
            RequireScope(verseId, leagueId);
            if (string.IsNullOrWhiteSpace(submissionId)) throw new ArgumentException("SubmissionId cannot be null or whitespace.", nameof(submissionId));

            var key = new CultRecordKey(ValhallaKeyEncoding.SubmissionKey(verseId, leagueId, submissionId));
            ValhallaSubmissionDocument? doc = _cache.Get<ValhallaSubmissionDocument>(key);
            return doc == null ? null : MapDocToSubmission(doc);
        }

        /// <inheritdoc />
        public IReadOnlyList<BenchmarkSubmissionReport> ListSubmissions(string verseId, string leagueId)
        {
            RequireScope(verseId, leagueId);
            return _cache.GetAll<ValhallaSubmissionDocument>()
                .Where(d => string.Equals(d.VerseId, verseId, StringComparison.Ordinal) &&
                            string.Equals(d.LeagueId, leagueId, StringComparison.Ordinal))
                .OrderBy(d => d.TimestampUtcTicks)
                .ThenBy(d => d.SubmissionId, StringComparer.Ordinal)
                .Select(MapDocToSubmission)
                .ToArray();
        }

        private static void ValidateDirectoryMarkers(string fullDir, IEnumerable<string>? extraForbiddenMarkers)
        {
            for (int i = 0; i < DefaultForbiddenStoreMarkers.Length; i++)
            {
                string marker = DefaultForbiddenStoreMarkers[i];
                string markerPath = Path.Combine(fullDir, marker);
                if (File.Exists(markerPath) || Directory.Exists(markerPath))
                {
                    throw new InvalidOperationException(
                        $"Refusing to open Valhalla store in '{fullDir}': forbidden store marker '{marker}' is present.");
                }
            }

            if (extraForbiddenMarkers != null)
            {
                foreach (string marker in extraForbiddenMarkers)
                {
                    if (string.IsNullOrWhiteSpace(marker))
                    {
                        throw new ArgumentException("Forbidden store markers cannot contain null or whitespace entries.", nameof(extraForbiddenMarkers));
                    }
                    string markerPath = Path.Combine(fullDir, marker);
                    if (File.Exists(markerPath) || Directory.Exists(markerPath))
                    {
                        throw new InvalidOperationException(
                            $"Refusing to open Valhalla store in '{fullDir}': forbidden store marker '{marker}' is present.");
                    }
                }
            }

            if (Directory.Exists(fullDir))
            {
                foreach (string entryPath in Directory.EnumerateFileSystemEntries(fullDir))
                {
                    string name = Path.GetFileName(entryPath);
                    if ((name.EndsWith(".cc", StringComparison.OrdinalIgnoreCase) &&
                         !string.Equals(name, "valhalla.cc", StringComparison.OrdinalIgnoreCase)) ||
                        (name.EndsWith(".cc.records", StringComparison.OrdinalIgnoreCase) &&
                         !string.Equals(name, "valhalla.cc.records", StringComparison.OrdinalIgnoreCase)))
                    {
                        throw new InvalidOperationException(
                            $"Refusing to open Valhalla store in '{fullDir}': foreign CultCache store '{name}' is present.");
                    }
                }
            }
        }

        private static bool HypothesisContentEquals(ValhallaHypothesisDocument a, ValhallaHypothesisDocument b)
        {
            return string.Equals(a.HypothesisId, b.HypothesisId, StringComparison.Ordinal)
                && string.Equals(a.VerseId, b.VerseId, StringComparison.Ordinal)
                && string.Equals(a.LeagueId, b.LeagueId, StringComparison.Ordinal)
                && a.CreatedUtcTicks == b.CreatedUtcTicks
                && a.CreatedOffsetMinutes == b.CreatedOffsetMinutes
                && string.Equals(a.Title, b.Title, StringComparison.Ordinal)
                && string.Equals(a.Summary, b.Summary, StringComparison.Ordinal)
                && string.Equals(a.CandidateBotId, b.CandidateBotId, StringComparison.Ordinal)
                && string.Equals(a.IncumbentBotId, b.IncumbentBotId, StringComparison.Ordinal)
                && string.Equals(a.EvalRunId, b.EvalRunId, StringComparison.Ordinal)
                && a.Accepted == b.Accepted
                && string.Equals(a.VerdictReason, b.VerdictReason, StringComparison.Ordinal);
        }

        private static bool ReplayContentEquals(ValhallaReplayDocument a, ValhallaReplayDocument b)
        {
            if (!string.Equals(a.VerseId, b.VerseId, StringComparison.Ordinal) ||
                !string.Equals(a.LeagueId, b.LeagueId, StringComparison.Ordinal) ||
                !string.Equals(a.RunId, b.RunId, StringComparison.Ordinal) ||
                a.FixtureIndex != b.FixtureIndex)
            {
                return false;
            }
            return a.EnvelopeBytes.AsSpan().SequenceEqual(b.EnvelopeBytes);
        }

        private static bool CandidateContentEquals(ValhallaCandidateDocument a, ValhallaCandidateDocument b)
        {
            return string.Equals(a.VerseId, b.VerseId, StringComparison.Ordinal)
                && string.Equals(a.LeagueId, b.LeagueId, StringComparison.Ordinal)
                && string.Equals(a.BotId, b.BotId, StringComparison.Ordinal)
                && string.Equals(a.ArchitectureId, b.ArchitectureId, StringComparison.Ordinal)
                && string.Equals(a.StrategyId, b.StrategyId, StringComparison.Ordinal)
                && a.SourceKind == b.SourceKind
                && string.Equals(a.SourceSha256, b.SourceSha256, StringComparison.Ordinal)
                && string.Equals(a.PolicyDslSource, b.PolicyDslSource, StringComparison.Ordinal)
                && string.Equals(a.Notes, b.Notes, StringComparison.Ordinal)
                && a.CreatedUtcTicks == b.CreatedUtcTicks
                && a.CreatedOffsetMinutes == b.CreatedOffsetMinutes
                && string.Equals(a.OntologyDigest, b.OntologyDigest, StringComparison.Ordinal);
        }

        private static bool SubmissionContentEquals(ValhallaSubmissionDocument a, ValhallaSubmissionDocument b)
        {
            if (!string.Equals(a.SubmissionId, b.SubmissionId, StringComparison.Ordinal) ||
                !string.Equals(a.RunId, b.RunId, StringComparison.Ordinal) ||
                a.TimestampUtcTicks != b.TimestampUtcTicks ||
                a.TimestampOffsetMinutes != b.TimestampOffsetMinutes ||
                a.Track != b.Track ||
                !string.Equals(a.VerseId, b.VerseId, StringComparison.Ordinal) ||
                !string.Equals(a.LeagueId, b.LeagueId, StringComparison.Ordinal) ||
                !string.Equals(a.HostClass, b.HostClass, StringComparison.Ordinal) ||
                !string.Equals(a.CandidateBotId, b.CandidateBotId, StringComparison.Ordinal) ||
                !string.Equals(a.IncumbentBotId, b.IncumbentBotId, StringComparison.Ordinal) ||
                !string.Equals(a.CandidateSourceSha256, b.CandidateSourceSha256, StringComparison.Ordinal) ||
                !string.Equals(a.IncumbentSourceSha256, b.IncumbentSourceSha256, StringComparison.Ordinal) ||
                a.Accepted != b.Accepted ||
                BitConverter.DoubleToInt64Bits(a.ConservativeLift) != BitConverter.DoubleToInt64Bits(b.ConservativeLift) ||
                !string.Equals(a.SummaryMarkdown, b.SummaryMarkdown, StringComparison.Ordinal) ||
                a.Reasons.Count != b.Reasons.Count ||
                !LeaderboardEntryDtoEquals(a.CandidateEntry, b.CandidateEntry) ||
                !LeaderboardEntryDtoEquals(a.IncumbentEntry, b.IncumbentEntry))
            {
                return false;
            }
            for (int i = 0; i < a.Reasons.Count; i++)
            {
                if (a.Reasons[i].Index != b.Reasons[i].Index ||
                    !string.Equals(a.Reasons[i].Message, b.Reasons[i].Message, StringComparison.Ordinal))
                {
                    return false;
                }
            }
            return true;
        }

        private static bool LeaderboardEntryDtoEquals(ValhallaLeaderboardEntryDto? a, ValhallaLeaderboardEntryDto? b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null) return false;
            if (!string.Equals(a.BotId, b.BotId, StringComparison.Ordinal) ||
                !string.Equals(a.ArchitectureId, b.ArchitectureId, StringComparison.Ordinal) ||
                !string.Equals(a.StrategyId, b.StrategyId, StringComparison.Ordinal) ||
                a.SourceKind != b.SourceKind ||
                !string.Equals(a.SourceSha256, b.SourceSha256, StringComparison.Ordinal) ||
                a.Status != b.Status ||
                a.Matches != b.Matches ||
                a.Wins != b.Wins ||
                a.Losses != b.Losses ||
                a.Draws != b.Draws ||
                a.Disqualified != b.Disqualified ||
                a.Faulted != b.Faulted ||
                a.DecisionCalls != b.DecisionCalls ||
                BitConverter.DoubleToInt64Bits(a.AvgCpuMs) != BitConverter.DoubleToInt64Bits(b.AvgCpuMs) ||
                BitConverter.DoubleToInt64Bits(a.MaxCpuMs) != BitConverter.DoubleToInt64Bits(b.MaxCpuMs) ||
                BitConverter.DoubleToInt64Bits(a.ConservativeScore) != BitConverter.DoubleToInt64Bits(b.ConservativeScore) ||
                BitConverter.DoubleToInt64Bits(a.Elo) != BitConverter.DoubleToInt64Bits(b.Elo) ||
                BitConverter.DoubleToInt64Bits(a.Mu) != BitConverter.DoubleToInt64Bits(b.Mu) ||
                BitConverter.DoubleToInt64Bits(a.Sigma) != BitConverter.DoubleToInt64Bits(b.Sigma) ||
                !string.Equals(a.OntologyDigest, b.OntologyDigest, StringComparison.Ordinal) ||
                a.RoleCounts.Count != b.RoleCounts.Count ||
                a.Metrics.Count != b.Metrics.Count)
            {
                return false;
            }
            for (int i = 0; i < a.RoleCounts.Count; i++)
            {
                if (!string.Equals(a.RoleCounts[i].RoleId, b.RoleCounts[i].RoleId, StringComparison.Ordinal) ||
                    a.RoleCounts[i].Count != b.RoleCounts[i].Count)
                {
                    return false;
                }
            }
            for (int i = 0; i < a.Metrics.Count; i++)
            {
                if (!string.Equals(a.Metrics[i].Key, b.Metrics[i].Key, StringComparison.Ordinal) ||
                    BitConverter.DoubleToInt64Bits(a.Metrics[i].Value) != BitConverter.DoubleToInt64Bits(b.Metrics[i].Value))
                {
                    return false;
                }
            }
            return true;
        }

        private static SubmissionKind ValidatePersistedSubmissionKind(int rawSourceKind, string context)
        {
            if (!Enum.IsDefined(typeof(SubmissionKind), rawSourceKind))
            {
                throw new InvalidDataException($"{context} has unsupported or retired SourceKind {rawSourceKind}.");
            }
            return (SubmissionKind)rawSourceKind;
        }

        private void ThrowIfReadOnly()
        {
            if (_readOnly)
            {
                throw new InvalidOperationException("CultCacheValhallaStore is opened read-only.");
            }
        }

        private static void RequireScope(string verseId, string leagueId)
        {
            if (string.IsNullOrWhiteSpace(verseId)) throw new ArgumentException("VerseId cannot be null or whitespace.", nameof(verseId));
            if (string.IsNullOrWhiteSpace(leagueId)) throw new ArgumentException("LeagueId cannot be null or whitespace.", nameof(leagueId));
        }

        private static DateTimeOffset FromTicksAndOffset(long utcTicks, int offsetMinutes)
            => new DateTimeOffset(utcTicks, TimeSpan.Zero).ToOffset(TimeSpan.FromMinutes(offsetMinutes));

        private static List<ValhallaChampionHistoryDto> CloneHistoryDtos(IEnumerable<ValhallaChampionHistoryDto> source)
        {
            var list = new List<ValhallaChampionHistoryDto>();
            foreach (ValhallaChampionHistoryDto h in source)
            {
                string elemKey = h.Sequence.ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
                list.Add(new ValhallaChampionHistoryDto
                {
                    ElementId = elemKey,
                    ElementKey = elemKey,
                    Sequence = h.Sequence,
                    PromotedUtcTicks = h.PromotedUtcTicks,
                    PromotedOffsetMinutes = h.PromotedOffsetMinutes,
                    ReplacedUtcTicks = h.ReplacedUtcTicks,
                    ReplacedOffsetMinutes = h.ReplacedOffsetMinutes,
                    BotId = h.BotId,
                    EvalRunId = h.EvalRunId,
                    SourceSha256 = h.SourceSha256,
                    ConservativeScore = h.ConservativeScore,
                    Elo = h.Elo,
                    Mu = h.Mu,
                    Sigma = h.Sigma
                });
            }
            return list;
        }

        private static List<ValhallaChampionHistoryDto> MergeChampionHistory(
            ValhallaChampionDocument? currentChamp,
            ChampionSlot nextChampion)
        {
            if (currentChamp == null)
            {
                return new List<ValhallaChampionHistoryDto>
                {
                    CreateHistoryDto(1, nextChampion.PromotedUtc, null, nextChampion)
                };
            }

            List<ValhallaChampionHistoryDto> merged = CloneHistoryDtos(currentChamp.History);
            int maxSeq = 0;
            for (int i = 0; i < merged.Count; i++)
            {
                if (merged[i].Sequence > maxSeq) maxSeq = merged[i].Sequence;
                if (merged[i].ReplacedUtcTicks == null)
                {
                    merged[i].ReplacedUtcTicks = nextChampion.PromotedUtc.UtcTicks;
                    merged[i].ReplacedOffsetMinutes = (int)nextChampion.PromotedUtc.Offset.TotalMinutes;
                }
            }
            merged.Add(CreateHistoryDto(maxSeq + 1, nextChampion.PromotedUtc, null, nextChampion));
            return merged;
        }

        private static ValhallaChampionHistoryDto CreateHistoryDto(
            int sequence,
            DateTimeOffset promotedUtc,
            DateTimeOffset? replacedUtc,
            ChampionSlot slot)
        {
            if (string.IsNullOrWhiteSpace(slot.EvalRunId))
            {
                throw new ArgumentException("ChampionSlot.EvalRunId cannot be null or whitespace in promotion history.", nameof(slot));
            }
            string elemKey = sequence.ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
            return new ValhallaChampionHistoryDto
            {
                ElementId = elemKey,
                ElementKey = elemKey,
                Sequence = sequence,
                PromotedUtcTicks = promotedUtc.UtcTicks,
                PromotedOffsetMinutes = (int)promotedUtc.Offset.TotalMinutes,
                ReplacedUtcTicks = replacedUtc?.UtcTicks,
                ReplacedOffsetMinutes = replacedUtc.HasValue ? (int?)replacedUtc.Value.Offset.TotalMinutes : null,
                BotId = slot.BotId,
                EvalRunId = slot.EvalRunId,
                SourceSha256 = slot.SourceSha256,
                ConservativeScore = slot.ConservativeScore,
                Elo = slot.Elo,
                Mu = slot.Mu,
                Sigma = slot.Sigma
            };
        }

        private static List<ValhallaChampionHistoryDto> MapHistoryToDtos(IReadOnlyList<ChampionHistoryEntry> history)
        {
            var list = new List<ValhallaChampionHistoryDto>(history.Count);
            for (int i = 0; i < history.Count; i++)
            {
                ChampionHistoryEntry h = history[i];
                string elemKey = h.Sequence.ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
                list.Add(new ValhallaChampionHistoryDto
                {
                    ElementId = elemKey,
                    ElementKey = elemKey,
                    Sequence = h.Sequence,
                    PromotedUtcTicks = h.PromotedUtc.UtcTicks,
                    PromotedOffsetMinutes = (int)h.PromotedUtc.Offset.TotalMinutes,
                    ReplacedUtcTicks = h.ReplacedUtc?.UtcTicks,
                    ReplacedOffsetMinutes = h.ReplacedUtc.HasValue ? (int?)h.ReplacedUtc.Value.Offset.TotalMinutes : null,
                    BotId = h.BotId,
                    EvalRunId = h.EvalRunId,
                    SourceSha256 = h.SourceSha256,
                    ConservativeScore = h.ConservativeScore,
                    Elo = h.Elo,
                    Mu = h.Mu,
                    Sigma = h.Sigma
                });
            }
            return list;
        }

        private static ValhallaChampionDocument MapChampionToDoc(
            ChampionSlot slot,
            List<ValhallaChampionHistoryDto>? overrideHistory)
        {
            return new ValhallaChampionDocument
            {
                VerseId = slot.VerseId,
                LeagueId = slot.LeagueId,
                ArchitectureId = slot.ArchitectureId,
                StrategyId = slot.StrategyId,
                BotId = slot.BotId,
                HostClass = slot.HostClass.ToString(),
                VerseRev = slot.VerseRev,
                CodeRev = slot.CodeRev,
                CatalogRev = slot.CatalogRev,
                OntologyDigest = slot.OntologyDigest,
                SourceSha256 = slot.SourceSha256,
                PromotedUtcTicks = slot.PromotedUtc.UtcTicks,
                PromotedOffsetMinutes = (int)slot.PromotedUtc.Offset.TotalMinutes,
                EvalRunId = slot.EvalRunId,
                ConservativeScore = slot.ConservativeScore,
                Elo = slot.Elo,
                Mu = slot.Mu,
                Sigma = slot.Sigma,
                History = overrideHistory ?? MapHistoryToDtos(slot.History)
            };
        }

        private static ChampionSlot MapDocToChampion(ValhallaChampionDocument doc)
        {
            var history = new ChampionHistoryEntry[doc.History.Count];
            for (int i = 0; i < doc.History.Count; i++)
            {
                ValhallaChampionHistoryDto h = doc.History[i];
                history[i] = new ChampionHistoryEntry(
                    sequence: h.Sequence,
                    promotedUtc: FromTicksAndOffset(h.PromotedUtcTicks, h.PromotedOffsetMinutes),
                    replacedUtc: h.ReplacedUtcTicks.HasValue
                        ? FromTicksAndOffset(h.ReplacedUtcTicks.Value, h.ReplacedOffsetMinutes ?? 0)
                        : (DateTimeOffset?)null,
                    botId: h.BotId,
                    evalRunId: h.EvalRunId,
                    sourceSha256: h.SourceSha256,
                    conservativeScore: h.ConservativeScore,
                    elo: h.Elo,
                    mu: h.Mu,
                    sigma: h.Sigma);
            }

            return new ChampionSlot(
                verseId: doc.VerseId,
                leagueId: doc.LeagueId,
                architectureId: doc.ArchitectureId,
                strategyId: doc.StrategyId,
                botId: doc.BotId,
                hostClass: HostDeterminismClass.Parse(doc.HostClass),
                verseRev: doc.VerseRev,
                codeRev: doc.CodeRev,
                catalogRev: doc.CatalogRev,
                ontologyDigest: doc.OntologyDigest,
                sourceSha256: doc.SourceSha256,
                promotedUtc: FromTicksAndOffset(doc.PromotedUtcTicks, doc.PromotedOffsetMinutes),
                evalRunId: doc.EvalRunId,
                conservativeScore: doc.ConservativeScore,
                elo: doc.Elo,
                mu: doc.Mu,
                sigma: doc.Sigma,
                history: history);
        }

        private static ValhallaCandidateDocument MapCandidateToDoc(BotCandidateSpec spec) => new ValhallaCandidateDocument
        {
            VerseId = spec.VerseId,
            LeagueId = spec.LeagueId,
            BotId = spec.BotId,
            ArchitectureId = spec.ArchitectureId,
            StrategyId = spec.StrategyId,
            SourceKind = (int)spec.SourceKind,
            SourceSha256 = spec.SourceSha256,
            PolicyDslSource = spec.PolicyDslSource,
            Notes = spec.Notes,
            CreatedUtcTicks = spec.CreatedUtc.UtcTicks,
            CreatedOffsetMinutes = (int)spec.CreatedUtc.Offset.TotalMinutes,
            OntologyDigest = spec.OntologyDigest
        };

        private static BotCandidateSpec MapDocToCandidate(ValhallaCandidateDocument doc) => new BotCandidateSpec(
            botId: doc.BotId,
            verseId: doc.VerseId,
            leagueId: doc.LeagueId,
            architectureId: doc.ArchitectureId,
            strategyId: doc.StrategyId,
            sourceKind: ValidatePersistedSubmissionKind(doc.SourceKind, $"Candidate '{doc.BotId}'"),
            sourceSha256: doc.SourceSha256,
            createdUtc: FromTicksAndOffset(doc.CreatedUtcTicks, doc.CreatedOffsetMinutes),
            policyDslSource: doc.PolicyDslSource,
            notes: doc.Notes,
            ontologyDigest: doc.OntologyDigest);

        private static ValhallaHypothesisDocument MapHypothesisToDoc(HypothesisRecord h) => new ValhallaHypothesisDocument
        {
            HypothesisId = h.HypothesisId,
            VerseId = h.VerseId,
            LeagueId = h.LeagueId,
            CreatedUtcTicks = h.CreatedUtc.UtcTicks,
            CreatedOffsetMinutes = (int)h.CreatedUtc.Offset.TotalMinutes,
            Title = h.Title,
            Summary = h.Summary,
            CandidateBotId = h.CandidateBotId,
            IncumbentBotId = h.IncumbentBotId,
            EvalRunId = h.EvalRunId,
            Accepted = h.Accepted,
            VerdictReason = h.VerdictReason
        };

        private static HypothesisRecord MapDocToHypothesis(ValhallaHypothesisDocument doc) => new HypothesisRecord(
            hypothesisId: doc.HypothesisId,
            verseId: doc.VerseId,
            leagueId: doc.LeagueId,
            createdUtc: FromTicksAndOffset(doc.CreatedUtcTicks, doc.CreatedOffsetMinutes),
            title: doc.Title,
            summary: doc.Summary,
            candidateBotId: doc.CandidateBotId,
            incumbentBotId: doc.IncumbentBotId,
            evalRunId: doc.EvalRunId,
            accepted: doc.Accepted,
            verdictReason: doc.VerdictReason);

        private static List<ValhallaMetricEntryDto> MapSortedMetrics(IReadOnlyDictionary<string, double> metrics)
        {
            var keys = new List<string>(metrics.Keys);
            keys.Sort(StringComparer.Ordinal);
            var list = new List<ValhallaMetricEntryDto>(keys.Count);
            for (int i = 0; i < keys.Count; i++)
            {
                string k = keys[i];
                list.Add(new ValhallaMetricEntryDto
                {
                    ElementId = k,
                    ElementKey = k,
                    Key = k,
                    Value = metrics[k]
                });
            }
            return list;
        }

        private static List<ValhallaRoleCountDto> MapSortedRoleCounts(IReadOnlyDictionary<string, int> roleCounts)
        {
            var keys = new List<string>(roleCounts.Keys);
            keys.Sort(StringComparer.Ordinal);
            var list = new List<ValhallaRoleCountDto>(keys.Count);
            for (int i = 0; i < keys.Count; i++)
            {
                string k = keys[i];
                list.Add(new ValhallaRoleCountDto
                {
                    ElementId = k,
                    ElementKey = k,
                    RoleId = k,
                    Count = roleCounts[k]
                });
            }
            return list;
        }

        private static ValhallaLeaderboardEntryDto MapLeaderboardEntryToDoc(LeaderboardEntry e) => new ValhallaLeaderboardEntryDto
        {
            ElementId = e.BotId,
            ElementKey = e.BotId,
            BotId = e.BotId,
            ArchitectureId = e.ArchitectureId,
            StrategyId = e.StrategyId,
            SourceKind = (int)e.SourceKind,
            SourceSha256 = e.SourceSha256,
            Status = (int)e.Status,
            Matches = e.Matches,
            Wins = e.Wins,
            Losses = e.Losses,
            Draws = e.Draws,
            Disqualified = e.Disqualified,
            Faulted = e.Faulted,
            DecisionCalls = e.DecisionCalls,
            AvgCpuMs = e.AvgCpuMs,
            MaxCpuMs = e.MaxCpuMs,
            ConservativeScore = e.ConservativeScore,
            Elo = e.Elo,
            Mu = e.Mu,
            Sigma = e.Sigma,
            RoleCounts = MapSortedRoleCounts(e.RoleCounts),
            Metrics = MapSortedMetrics(e.Metrics),
            OntologyDigest = e.OntologyDigest
        };

        private static LeaderboardEntry MapDocToLeaderboardEntry(ValhallaLeaderboardEntryDto d)
        {
            var roles = new Dictionary<string, int>(d.RoleCounts.Count, StringComparer.Ordinal);
            for (int i = 0; i < d.RoleCounts.Count; i++)
            {
                roles[d.RoleCounts[i].RoleId] = d.RoleCounts[i].Count;
            }
            var metrics = new Dictionary<string, double>(d.Metrics.Count, StringComparer.Ordinal);
            for (int i = 0; i < d.Metrics.Count; i++)
            {
                metrics[d.Metrics[i].Key] = d.Metrics[i].Value;
            }
            SubmissionKind sourceKind = ValidatePersistedSubmissionKind(d.SourceKind, $"LeaderboardEntry '{d.BotId}'");
            return new LeaderboardEntry(
                botId: d.BotId,
                architectureId: d.ArchitectureId,
                strategyId: d.StrategyId,
                sourceKind: sourceKind,
                sourceSha256: d.SourceSha256,
                status: (CompetitorStatus)d.Status,
                matches: d.Matches,
                wins: d.Wins,
                losses: d.Losses,
                draws: d.Draws,
                disqualified: d.Disqualified,
                faulted: d.Faulted,
                decisionCalls: d.DecisionCalls,
                avgCpuMs: d.AvgCpuMs,
                maxCpuMs: d.MaxCpuMs,
                conservativeScore: d.ConservativeScore,
                elo: d.Elo,
                mu: d.Mu,
                sigma: d.Sigma,
                roleCounts: roles,
                metrics: metrics,
                ontologyDigest: d.OntologyDigest);
        }

        private static ValhallaRunSummaryDocument MapRunSummaryToDoc(BenchmarkRunResult result)
        {
            BenchmarkRunMetadata m = result.Metadata;
            var rosterSides = new List<ValhallaSideSpecDto>(m.Roster.SideCount);
            for (int s = 0; s < m.Roster.SideCount; s++)
            {
                string elemKey = s.ToString("D4", System.Globalization.CultureInfo.InvariantCulture);
                rosterSides.Add(new ValhallaSideSpecDto
                {
                    ElementId = elemKey,
                    ElementKey = elemKey,
                    SideIndex = s,
                    RoleId = m.Roster.Sides[s].RoleId,
                    UnitCount = m.Roster.Sides[s].UnitCount
                });
            }

            var lb = new List<ValhallaLeaderboardEntryDto>(result.Leaderboard.Count);
            for (int i = 0; i < result.Leaderboard.Count; i++)
            {
                lb.Add(MapLeaderboardEntryToDoc(result.Leaderboard[i]));
            }

            var hashKeys = new List<string>(result.SubmissionHashesByBotId.Keys);
            hashKeys.Sort(StringComparer.Ordinal);
            var hashes = new List<ValhallaStringHashEntryDto>(hashKeys.Count);
            for (int i = 0; i < hashKeys.Count; i++)
            {
                string botId = hashKeys[i];
                hashes.Add(new ValhallaStringHashEntryDto
                {
                    ElementId = botId,
                    ElementKey = botId,
                    BotId = botId,
                    Sha256 = result.SubmissionHashesByBotId[botId]
                });
            }

            var warnings = new List<ValhallaWarningDto>(result.Warnings.Count);
            for (int i = 0; i < result.Warnings.Count; i++)
            {
                string elemKey = i.ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
                warnings.Add(new ValhallaWarningDto
                {
                    ElementId = elemKey,
                    ElementKey = elemKey,
                    Index = i,
                    Message = result.Warnings[i]
                });
            }

            return new ValhallaRunSummaryDocument
            {
                RunId = m.RunId,
                TimestampUtcTicks = m.TimestampUtc.UtcTicks,
                TimestampOffsetMinutes = (int)m.TimestampUtc.Offset.TotalMinutes,
                Track = (int)m.Track,
                VerseId = m.VerseId,
                LeagueId = m.LeagueId,
                VerseRev = m.VerseRev,
                CodeRev = m.CodeRev,
                CatalogRev = m.CatalogRev,
                OntologyDigest = m.OntologyDigest,
                HostClass = m.HostClass.ToString(),
                CpuBudgetMs = m.CpuBudgetMs,
                CpuPolicy = (int)m.CpuPolicy,
                RosterSides = rosterSides,
                AnchorBotId = m.AnchorBotId,
                FixtureCount = m.FixtureCount,
                SeedCount = m.SeedCount,
                Mirrors = m.Mirrors,
                Leaderboard = lb,
                SubmissionHashes = hashes,
                Warnings = warnings,
                CpuWarmupCalls = m.CpuWarmupCalls,
                CpuConsecutiveViolationsToForfeit = m.CpuConsecutiveViolationsToForfeit,
                OpenSkillConfig = m.OpenSkillConfig == null
                    ? null
                    : new ValhallaOpenSkillConfigDto
                    {
                        InitialMu = m.OpenSkillConfig.InitialMu,
                        InitialSigma = m.OpenSkillConfig.InitialSigma,
                        Beta = m.OpenSkillConfig.Beta,
                        Tau = m.OpenSkillConfig.Tau,
                        Kappa = m.OpenSkillConfig.Kappa,
                        EloScale = m.OpenSkillConfig.EloScale,
                        BaselineElo = m.OpenSkillConfig.BaselineElo
                    }
            };
        }

        private static BenchmarkRunMetadata MapDocToRunMetadata(ValhallaRunSummaryDocument doc)
        {
            var sides = doc.RosterSides
                .OrderBy(s => s.SideIndex)
                .Select(s => new SideSpec(s.RoleId, s.UnitCount))
                .ToArray();

            OpenSkillConfig? osConfig = doc.OpenSkillConfig == null
                ? null
                : new OpenSkillConfig(
                    initialMu: doc.OpenSkillConfig.InitialMu,
                    initialSigma: doc.OpenSkillConfig.InitialSigma,
                    beta: doc.OpenSkillConfig.Beta,
                    tau: doc.OpenSkillConfig.Tau,
                    kappa: doc.OpenSkillConfig.Kappa,
                    eloScale: doc.OpenSkillConfig.EloScale,
                    baselineElo: doc.OpenSkillConfig.BaselineElo);

            return new BenchmarkRunMetadata(
                runId: doc.RunId,
                timestampUtc: FromTicksAndOffset(doc.TimestampUtcTicks, doc.TimestampOffsetMinutes),
                track: (BenchmarkTrack)doc.Track,
                verseId: doc.VerseId,
                leagueId: doc.LeagueId,
                verseRev: doc.VerseRev,
                codeRev: doc.CodeRev,
                catalogRev: doc.CatalogRev,
                ontologyDigest: doc.OntologyDigest,
                hostClass: HostDeterminismClass.Parse(doc.HostClass),
                cpuBudgetMs: doc.CpuBudgetMs,
                cpuPolicy: (CpuBudgetPolicy)doc.CpuPolicy,
                roster: new VerseRosterSpec(sides),
                anchorBotId: doc.AnchorBotId,
                fixtureCount: doc.FixtureCount,
                seedCount: doc.SeedCount,
                mirrors: doc.Mirrors,
                cpuWarmupCalls: doc.CpuWarmupCalls,
                cpuConsecutiveViolationsToForfeit: doc.CpuConsecutiveViolationsToForfeit ?? 1,
                openSkillConfig: osConfig);
        }

        private static ValhallaRunTelemetryDocument MapRunTelemetryToDoc(BenchmarkRunResult result)
        {
            BenchmarkRunMetadata m = result.Metadata;
            var fixtures = new List<ValhallaFixtureDto>(result.Fixtures.Count);

            for (int i = 0; i < result.Fixtures.Count; i++)
            {
                MatchFixtureResult fx = result.Fixtures[i];
                string fxKey = fx.Fixture.FixtureIndex.ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
                List<SideMatchResult> orderedSides = fx.SideResults.OrderBy(sr => sr.SideId).ToList();
                var slots = new List<ValhallaFixtureSlotDto>(orderedSides.Count);

                for (int s = 0; s < orderedSides.Count; s++)
                {
                    SideMatchResult sr = orderedSides[s];
                    string sideKey = sr.SideId.ToString("D4", System.Globalization.CultureInfo.InvariantCulture);
                    slots.Add(new ValhallaFixtureSlotDto
                    {
                        ElementId = sideKey,
                        ElementKey = sideKey,
                        SideId = sr.SideId,
                        RoleId = sr.RoleId,
                        UnitCount = sr.UnitCount,
                        BotId = sr.BotId,
                        Rank = sr.Rank,
                        Disqualified = sr.Disqualified,
                        Faulted = sr.Faulted,
                        FaultMessage = sr.FaultMessage,
                        DecisionStopwatchTicks = sr.DecisionStopwatchTicks,
                        DecisionCalls = sr.DecisionCalls,
                        MaxDecisionMs = sr.MaxDecisionMs,
                        Metrics = MapSortedMetrics(sr.Metrics),
                        PostWarmupDecisionStopwatchTicks = sr.PostWarmupDecisionStopwatchTicks,
                        PostWarmupDecisionCalls = sr.PostWarmupDecisionCalls
                    });
                }

                fixtures.Add(new ValhallaFixtureDto
                {
                    ElementId = fxKey,
                    ElementKey = fxKey,
                    FixtureIndex = fx.Fixture.FixtureIndex,
                    ScenarioId = fx.Fixture.ScenarioId,
                    Seed = fx.Fixture.Seed,
                    VariantTag = fx.Fixture.VariantTag,
                    EndReason = (int)fx.EndReason,
                    SimTime = fx.SimTime,
                    TickCount = fx.TickCount,
                    FinalDigest = fx.FinalDigest,
                    FaultMessage = fx.FaultMessage,
                    SideResults = slots
                });
            }

            return new ValhallaRunTelemetryDocument
            {
                VerseId = m.VerseId,
                LeagueId = m.LeagueId,
                RunId = m.RunId,
                Fixtures = fixtures
            };
        }

        private static ValhallaReplayDocument MapReplayToDoc(
            string verseId,
            string leagueId,
            string runId,
            int fixtureIndex,
            ValhallaReplayEnvelope replay) => new ValhallaReplayDocument
            {
                VerseId = verseId,
                LeagueId = leagueId,
                RunId = runId,
                FixtureIndex = fixtureIndex,
                EnvelopeBytes = replay.ToBytes()
            };

        private static ValhallaSubmissionDocument MapSubmissionToDoc(BenchmarkSubmissionReport r)
        {
            var reasons = new List<ValhallaWarningDto>(r.Verdict.Reasons.Count);
            for (int i = 0; i < r.Verdict.Reasons.Count; i++)
            {
                string elemKey = i.ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
                reasons.Add(new ValhallaWarningDto
                {
                    ElementId = elemKey,
                    ElementKey = elemKey,
                    Index = i,
                    Message = r.Verdict.Reasons[i]
                });
            }

            return new ValhallaSubmissionDocument
            {
                SubmissionId = r.SubmissionId,
                RunId = r.RunId,
                TimestampUtcTicks = r.TimestampUtc.UtcTicks,
                TimestampOffsetMinutes = (int)r.TimestampUtc.Offset.TotalMinutes,
                Track = (int)r.Track,
                VerseId = r.VerseId,
                LeagueId = r.LeagueId,
                HostClass = r.HostClass.ToString(),
                CandidateBotId = r.CandidateBotId,
                IncumbentBotId = r.IncumbentBotId,
                CandidateSourceSha256 = r.CandidateSourceSha256,
                IncumbentSourceSha256 = r.IncumbentSourceSha256,
                Accepted = r.Verdict.Accepted,
                ConservativeLift = r.Verdict.ConservativeLift,
                Reasons = reasons,
                CandidateEntry = r.Verdict.CandidateEntry == null ? null : MapLeaderboardEntryToDoc(r.Verdict.CandidateEntry),
                IncumbentEntry = r.Verdict.IncumbentEntry == null ? null : MapLeaderboardEntryToDoc(r.Verdict.IncumbentEntry),
                SummaryMarkdown = r.SummaryMarkdown
            };
        }

        private static BenchmarkSubmissionReport MapDocToSubmission(ValhallaSubmissionDocument d)
        {
            var reasons = d.Reasons
                .OrderBy(r => r.Index)
                .Select(r => r.Message)
                .ToArray();

            var verdict = new PromotionVerdict(
                accepted: d.Accepted,
                reasons: reasons,
                conservativeLift: d.ConservativeLift,
                candidateEntry: d.CandidateEntry == null ? null : MapDocToLeaderboardEntry(d.CandidateEntry),
                incumbentEntry: d.IncumbentEntry == null ? null : MapDocToLeaderboardEntry(d.IncumbentEntry),
                candidateBotId: d.CandidateBotId,
                incumbentBotId: d.IncumbentBotId);

            return new BenchmarkSubmissionReport(
                submissionId: d.SubmissionId,
                runId: d.RunId,
                timestampUtc: FromTicksAndOffset(d.TimestampUtcTicks, d.TimestampOffsetMinutes),
                track: (BenchmarkTrack)d.Track,
                verseId: d.VerseId,
                leagueId: d.LeagueId,
                hostClass: HostDeterminismClass.Parse(d.HostClass),
                candidateBotId: d.CandidateBotId,
                incumbentBotId: d.IncumbentBotId,
                candidateSourceSha256: d.CandidateSourceSha256,
                incumbentSourceSha256: d.IncumbentSourceSha256,
                verdict: verdict,
                summaryMarkdown: d.SummaryMarkdown);
        }
    }
}
