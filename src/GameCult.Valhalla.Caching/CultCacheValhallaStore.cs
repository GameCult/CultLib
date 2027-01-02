using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using GameCult.Caching;
using GameCult.Caching.MessagePack;

namespace GameCult.Valhalla.Caching
{
    /// <summary>
    /// Atomic, multi-key CultCache v5 directory store implementation of <see cref="IValhallaStore"/>.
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
        /// Opens or creates a Valhalla CultCache v5 directory store at <paramref name="directoryPath"/>.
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

            if (seed.History.Count != 0)
            {
                throw new ArgumentException("SeedChampion requires empty History on a fresh seed.", nameof(seed));
            }
            if (seed.EvalRunId.Length > 0 && string.IsNullOrWhiteSpace(seed.EvalRunId))
            {
                throw new ArgumentException("SeedChampion EvalRunId cannot be whitespace; use empty string for an unrated baseline seed.", nameof(seed));
            }
            if (!double.IsFinite(seed.ConservativeScore) || !double.IsFinite(seed.Elo) ||
                !double.IsFinite(seed.Mu) || !double.IsFinite(seed.Sigma) || seed.Sigma <= 0.0 ||
                Math.Abs(seed.ConservativeScore - (seed.Mu - 3.0 * seed.Sigma)) > 1e-6)
            {
                throw new ArgumentException("SeedChampion requires finite ratings with positive Sigma and ConservativeScore == Mu - 3 * Sigma.", nameof(seed));
            }

            var champKey = new CultRecordKey(ValhallaKeyEncoding.ChampionKey(seed.VerseId, seed.LeagueId, seed.ArchitectureId, seed.StrategyId));
            var candKey = new CultRecordKey(ValhallaKeyEncoding.CandidateKey(seed.VerseId, seed.LeagueId, seed.BotId));
            bool hasEvalRun = !string.IsNullOrEmpty(seed.EvalRunId);
            CultRecordKey? runKey = hasEvalRun ? new CultRecordKey(ValhallaKeyEncoding.RunSummaryKey(seed.VerseId, seed.LeagueId, seed.EvalRunId)) : (CultRecordKey?)null;
            CultRecordKey? telemetryKey = hasEvalRun ? new CultRecordKey(ValhallaKeyEncoding.RunTelemetryKey(seed.VerseId, seed.LeagueId, seed.EvalRunId)) : (CultRecordKey?)null;

            lock (_commitLock)
            {
                _cache.PullAllBackingStoresAsync().GetAwaiter().GetResult();

                for (int attempt = 1; attempt <= MaxCommitAttempts; attempt++)
                {
                    ValhallaChampionDocument? currentChamp = _cache.Get<ValhallaChampionDocument>(champKey);
                    if (currentChamp != null)
                    {
                        return false;
                    }

                    ValhallaCandidateDocument? currentCand = _cache.Get<ValhallaCandidateDocument>(candKey);
                    ValhallaRunSummaryDocument? evalRun = runKey.HasValue ? _cache.Get<ValhallaRunSummaryDocument>(runKey.Value) : null;
                    ValhallaRunTelemetryDocument? evalTelemetry = telemetryKey.HasValue ? _cache.Get<ValhallaRunTelemetryDocument>(telemetryKey.Value) : null;

                    if (hasEvalRun)
                    {
                        if (evalRun == null || evalTelemetry == null)
                        {
                            throw new InvalidOperationException(
                                $"SeedChampion referenced EvalRun '{seed.EvalRunId}' does not exist in ({seed.VerseId}, {seed.LeagueId}); refusing seed.");
                        }

                        BenchmarkRunResult evalRunResult = ReconstructRunResult(evalRun, evalTelemetry, includeReplays: false);
                        PromotionVerdict verdict = PromotionGate.Evaluate(evalRunResult, seed.BotId, incumbent: null);
                        if (!verdict.Accepted || verdict.CandidateEntry == null)
                        {
                            throw new InvalidOperationException(
                                $"SeedChampion referenced EvalRun '{seed.EvalRunId}' failed PromotionGate for '{seed.BotId}': {string.Join("; ", verdict.Reasons)}");
                        }

                        LeaderboardEntry evalEntry = verdict.CandidateEntry;
                        ValidateSlotAgainstEvalRun(seed, evalRunResult.Metadata, evalEntry, seed.EvalRunId);
                        ValidateCandidateProvenance(
                            currentCand,
                            seed.BotId,
                            seed.ArchitectureId,
                            seed.StrategyId,
                            seed.SourceSha256,
                            seed.OntologyDigest,
                            evalEntry.SourceKind,
                            requireRegisteredForNonBuiltIn: true,
                            context: "SeedChampion");
                    }
                    else if (currentCand != null)
                    {
                        SubmissionKind candKind = ValidatePersistedSubmissionKind(currentCand.SourceKind, $"Candidate '{seed.BotId}'");
                        ValidateCandidateProvenance(
                            currentCand,
                            seed.BotId,
                            seed.ArchitectureId,
                            seed.StrategyId,
                            seed.SourceSha256,
                            seed.OntologyDigest,
                            candKind,
                            requireRegisteredForNonBuiltIn: false,
                            context: "SeedChampion");
                    }

                    ValhallaChampionDocument seedDoc = MapChampionToDoc(seed, overrideHistory: null);
                    bool committed;
                    try
                    {
                        committed = _cache.Commit(batch =>
                        {
                            batch.Expect(champKey, currentChamp);
                            batch.Expect(candKey, currentCand);
                            if (runKey.HasValue && telemetryKey.HasValue)
                            {
                                batch.Expect(runKey.Value, evalRun);
                                batch.Expect(telemetryKey.Value, evalTelemetry);
                            }
                            batch.Upsert(seedDoc, new CultRecordHandle<ValhallaChampionDocument>(champKey));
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

                throw new InvalidOperationException($"SeedChampion lost race on '{champKey.Value}' after {MaxCommitAttempts} attempts.");
            }
        }

        /// <inheritdoc />
        public LeagueRosterState GetRoster(string verseId, string leagueId)
        {
            RequireScope(verseId, leagueId);

            lock (_commitLock)
            {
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
            CultRecordKey? incCandKey = normalizedExpectedIncumbent != null
                ? new CultRecordKey(ValhallaKeyEncoding.CandidateKey(verseId, leagueId, normalizedExpectedIncumbent))
                : (CultRecordKey?)null;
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
                    ValhallaCandidateDocument? incumbentCand = incCandKey.HasValue ? _cache.Get<ValhallaCandidateDocument>(incCandKey.Value) : null;
                    ValhallaRunSummaryDocument? evalRun = _cache.Get<ValhallaRunSummaryDocument>(runKey);
                    ValhallaRunTelemetryDocument? evalTelemetry = _cache.Get<ValhallaRunTelemetryDocument>(telemetryKey);

                    if (normalizedExpectedIncumbent == null)
                    {
                        if (currentChamp != null)
                        {
                            return false;
                        }
                    }
                    else
                    {
                        if (currentChamp == null || !string.Equals(currentChamp.BotId, normalizedExpectedIncumbent, StringComparison.Ordinal))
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

                    if (evalRun == null)
                    {
                        throw new InvalidOperationException(
                            $"Referenced EvalRun '{nextChampion.EvalRunId}' does not exist in ({verseId}, {leagueId}); refusing promotion.");
                    }
                    if (evalTelemetry == null)
                    {
                        throw new InvalidOperationException(
                            $"EvalRun '{nextChampion.EvalRunId}' is missing run telemetry in ({verseId}, {leagueId}); refusing promotion.");
                    }

                    BenchmarkRunResult evalRunResult = ReconstructRunResult(evalRun, evalTelemetry, includeReplays: false);
                    ChampionSlot? incumbentSlot = currentChamp != null ? MapDocToChampion(currentChamp) : null;

                    PromotionVerdict verdict = PromotionGate.Evaluate(
                        evalRunResult,
                        candidateBotId: nextChampion.BotId,
                        incumbent: incumbentSlot);
                    if (!verdict.Accepted || verdict.CandidateEntry == null)
                    {
                        throw new InvalidOperationException(
                            $"PromotionGate rejected promotion of '{nextChampion.BotId}' from EvalRun '{nextChampion.EvalRunId}': {string.Join("; ", verdict.Reasons)}");
                    }

                    if (incumbentSlot != null && (!double.IsFinite(verdict.ConservativeLift) || verdict.ConservativeLift <= 0.0))
                    {
                        throw new InvalidOperationException(
                            $"Candidate '{nextChampion.BotId}' ConservativeLift ({verdict.ConservativeLift:F6}) must be > 0 against incumbent '{incumbentSlot.BotId}' in EvalRun '{nextChampion.EvalRunId}'.");
                    }

                    LeaderboardEntry evalEntry = verdict.CandidateEntry;
                    ValidateSlotAgainstEvalRun(nextChampion, evalRunResult.Metadata, evalEntry, nextChampion.EvalRunId);

                    ValidateCandidateProvenance(
                        currentCand,
                        nextChampion.BotId,
                        nextChampion.ArchitectureId,
                        nextChampion.StrategyId,
                        nextChampion.SourceSha256,
                        nextChampion.OntologyDigest,
                        evalEntry.SourceKind,
                        requireRegisteredForNonBuiltIn: true,
                        context: "TryPromoteChampion");

                    if (incumbentSlot != null)
                    {
                        LeaderboardEntry incEntry = verdict.IncumbentEntry ?? throw new InvalidOperationException(
                            $"Expected incumbent '{incumbentSlot.BotId}' missing from PromotionVerdict.");
                        ValidateCandidateProvenance(
                            incumbentCand,
                            incumbentSlot.BotId,
                            incumbentSlot.ArchitectureId,
                            incumbentSlot.StrategyId,
                            incumbentSlot.SourceSha256,
                            evalRunResult.Metadata.OntologyDigest,
                            incEntry.SourceKind,
                            requireRegisteredForNonBuiltIn: true,
                            context: "TryPromoteChampion incumbent");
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
                            if (incCandKey.HasValue)
                            {
                                batch.Expect(incCandKey.Value, incumbentCand);
                            }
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

            var champKey = new CultRecordKey(ValhallaKeyEncoding.ChampionKey(verseId, leagueId, architectureId, strategyId));
            lock (_commitLock)
            {
                for (int attempt = 1; attempt <= MaxCommitAttempts; attempt++)
                {
                    _cache.PullAllBackingStoresAsync().GetAwaiter().GetResult();

                    ValhallaChampionDocument? existing = _cache.Get<ValhallaChampionDocument>(champKey);
                    if (existing == null || !string.Equals(existing.BotId, expectedBotId, StringComparison.Ordinal))
                    {
                        return false;
                    }

                    CultRecordKey? runKey = null;
                    CultRecordKey? telemetryKey = null;
                    ValhallaRunSummaryDocument? evalRun = null;
                    ValhallaRunTelemetryDocument? evalTelemetry = null;

                    if (!string.IsNullOrEmpty(existing.EvalRunId))
                    {
                        runKey = new CultRecordKey(ValhallaKeyEncoding.RunSummaryKey(verseId, leagueId, existing.EvalRunId));
                        telemetryKey = new CultRecordKey(ValhallaKeyEncoding.RunTelemetryKey(verseId, leagueId, existing.EvalRunId));
                        evalRun = _cache.Get<ValhallaRunSummaryDocument>(runKey.Value);
                        evalTelemetry = _cache.Get<ValhallaRunTelemetryDocument>(telemetryKey.Value);

                        if (evalRun == null || evalTelemetry == null)
                        {
                            throw new InvalidOperationException(
                                $"Incumbent '{existing.BotId}' references missing EvalRun '{existing.EvalRunId}'; refusing RefreshIncumbentRating.");
                        }

                        ValhallaLeaderboardEntryDto? row = evalRun.Leaderboard.FirstOrDefault(r =>
                            string.Equals(r.BotId, existing.BotId, StringComparison.Ordinal));
                        if (row == null ||
                            !string.Equals(row.SourceSha256, existing.SourceSha256, StringComparison.Ordinal) ||
                            !string.Equals(row.ArchitectureId, existing.ArchitectureId, StringComparison.Ordinal) ||
                            !string.Equals(row.StrategyId, existing.StrategyId, StringComparison.Ordinal))
                        {
                            throw new InvalidOperationException(
                                $"Incumbent '{existing.BotId}' provenance does not match referenced EvalRun '{existing.EvalRunId}'; refusing RefreshIncumbentRating.");
                        }
                        if (!(Math.Abs(conservativeScore - row.ConservativeScore) <= 1e-6) ||
                            !(Math.Abs(elo - row.Elo) <= 1e-6) ||
                            !(Math.Abs(mu - row.Mu) <= 1e-6) ||
                            !(Math.Abs(sigma - row.Sigma) <= 1e-6))
                        {
                            throw new InvalidOperationException(
                                $"Incumbent '{existing.BotId}' ratings (ConservativeScore={conservativeScore}, Elo={elo}, Mu={mu}, Sigma={sigma}) " +
                                $"do not match referenced EvalRun '{existing.EvalRunId}' entry ratings (ConservativeScore={row.ConservativeScore}, Elo={row.Elo}, Mu={row.Mu}, Sigma={row.Sigma}); refusing RefreshIncumbentRating.");
                        }
                    }

                    var nextDoc = new ValhallaChampionDocument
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

                    bool committed;
                    try
                    {
                        committed = _cache.Commit(batch =>
                        {
                            batch.Expect(champKey, existing);
                            if (runKey.HasValue)
                            {
                                batch.Expect(runKey.Value, evalRun);
                            }
                            if (telemetryKey.HasValue)
                            {
                                batch.Expect(telemetryKey.Value, evalTelemetry);
                            }
                            batch.Upsert(nextDoc, new CultRecordHandle<ValhallaChampionDocument>(champKey));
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
                }

                throw new InvalidOperationException($"RefreshIncumbentRating lost race on '{champKey.Value}' after {MaxCommitAttempts} attempts.");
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
            lock (_commitLock)
            {
                return _cache.GetAll<ValhallaCandidateDocument>()
                    .Where(d => string.Equals(d.VerseId, verseId, StringComparison.Ordinal) &&
                                string.Equals(d.LeagueId, leagueId, StringComparison.Ordinal))
                    .OrderBy(d => d.BotId, StringComparer.Ordinal)
                    .Select(MapDocToCandidate)
                    .ToArray();
            }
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
            lock (_commitLock)
            {
                return _cache.GetAll<ValhallaHypothesisDocument>()
                    .Where(d => string.Equals(d.VerseId, verseId, StringComparison.Ordinal) &&
                                string.Equals(d.LeagueId, leagueId, StringComparison.Ordinal))
                    .OrderBy(d => d.CreatedUtcTicks)
                    .ThenBy(d => d.HypothesisId, StringComparer.Ordinal)
                    .Select(MapDocToHypothesis)
                    .ToArray();
            }
        }

        /// <inheritdoc />
        public void SaveRun(BenchmarkRunResult result)
        {
            if (result == null) throw new ArgumentNullException(nameof(result));
            ThrowIfReadOnly();

            ValidateRunForSave(result);

            BenchmarkRunMetadata m = result.Metadata;
            var summaryKey = new CultRecordKey(ValhallaKeyEncoding.RunSummaryKey(m.VerseId, m.LeagueId, m.RunId));
            var telemetryKey = new CultRecordKey(ValhallaKeyEncoding.RunTelemetryKey(m.VerseId, m.LeagueId, m.RunId));

            var inlineByIndex = new Dictionary<int, ValhallaReplayDocument>();
            for (int i = 0; i < result.Fixtures.Count; i++)
            {
                MatchFixtureResult fx = result.Fixtures[i];
                if (fx.Replay != null)
                {
                    inlineByIndex[fx.Fixture.FixtureIndex] = MapReplayToDoc(m.VerseId, m.LeagueId, m.RunId, fx.Fixture.FixtureIndex, fx.Replay);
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

                    ValhallaReplayDocument[] existingRunReplays = _cache.GetAll<ValhallaReplayDocument>()
                        .Where(d => string.Equals(d.VerseId, m.VerseId, StringComparison.Ordinal) &&
                                    string.Equals(d.LeagueId, m.LeagueId, StringComparison.Ordinal) &&
                                    string.Equals(d.RunId, m.RunId, StringComparison.Ordinal))
                        .ToArray();
                    for (int i = 0; i < existingRunReplays.Length; i++)
                    {
                        ValhallaReplayDocument existingReplay = existingRunReplays[i];
                        if (existingReplay.FixtureIndex < 0 || existingReplay.FixtureIndex >= result.Fixtures.Count)
                        {
                            throw new InvalidOperationException(
                                $"Pre-existing replay for run '{m.RunId}' has out-of-range FixtureIndex {existingReplay.FixtureIndex} (FixtureCount={result.Fixtures.Count}); rejecting SaveRun.");
                        }
                        ValhallaReplayEnvelope decodedExisting = ValhallaReplayEnvelope.Read(existingReplay.EnvelopeBytes);
                        ValidateReplayAgainstStoredRun(summaryDoc, telemetryDoc, existingReplay.FixtureIndex, decodedExisting);
                    }

                    var fixtureReplayKeys = new CultRecordKey[result.Fixtures.Count];
                    var curReplays = new ValhallaReplayDocument?[result.Fixtures.Count];
                    for (int fxIdx = 0; fxIdx < result.Fixtures.Count; fxIdx++)
                    {
                        var rKey = new CultRecordKey(ValhallaKeyEncoding.ReplayKey(m.VerseId, m.LeagueId, m.RunId, fxIdx));
                        fixtureReplayKeys[fxIdx] = rKey;
                        ValhallaReplayDocument? curDoc = _cache.Get<ValhallaReplayDocument>(rKey);
                        curReplays[fxIdx] = curDoc;
                        if (curDoc != null)
                        {
                            ValhallaReplayEnvelope decodedCur = ValhallaReplayEnvelope.Read(curDoc.EnvelopeBytes);
                            ValidateReplayAgainstStoredRun(summaryDoc, telemetryDoc, fxIdx, decodedCur);
                            if (inlineByIndex.TryGetValue(fxIdx, out ValhallaReplayDocument? inlineDoc) &&
                                !ReplayContentEquals(curDoc, inlineDoc))
                            {
                                throw new InvalidOperationException(
                                    $"Replay conflict for key '{rKey.Value}'; rejecting entire SaveRun batch.");
                            }
                        }
                    }

                    bool committed;
                    try
                    {
                        committed = _cache.Commit(batch =>
                        {
                            batch.Expect(summaryKey, curSummary);
                            batch.Expect(telemetryKey, curTelemetry);
                            for (int fxIdx = 0; fxIdx < result.Fixtures.Count; fxIdx++)
                            {
                                batch.Expect(fixtureReplayKeys[fxIdx], curReplays[fxIdx]);
                            }

                            batch.Upsert(summaryDoc, new CultRecordHandle<ValhallaRunSummaryDocument>(summaryKey));
                            batch.Upsert(telemetryDoc, new CultRecordHandle<ValhallaRunTelemetryDocument>(telemetryKey));
                            for (int fxIdx = 0; fxIdx < result.Fixtures.Count; fxIdx++)
                            {
                                if (curReplays[fxIdx] == null &&
                                    inlineByIndex.TryGetValue(fxIdx, out ValhallaReplayDocument? inlineDoc))
                                {
                                    batch.Upsert(inlineDoc, new CultRecordHandle<ValhallaReplayDocument>(fixtureReplayKeys[fxIdx]));
                                }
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

            lock (_commitLock)
            {
                ValhallaRunSummaryDocument? summary = _cache.Get<ValhallaRunSummaryDocument>(summaryKey);
                ValhallaRunTelemetryDocument? telemetry = _cache.Get<ValhallaRunTelemetryDocument>(telemetryKey);
                if (summary == null || telemetry == null)
                {
                    return null;
                }

                return ReconstructRunResult(summary, telemetry, includeReplays);
            }
        }

        /// <inheritdoc />
        public IReadOnlyList<BenchmarkRunMetadata> ListRunSummaries(string verseId, string leagueId)
        {
            RequireScope(verseId, leagueId);
            lock (_commitLock)
            {
                return _cache.GetAll<ValhallaRunSummaryDocument>()
                    .Where(d => string.Equals(d.VerseId, verseId, StringComparison.Ordinal) &&
                                string.Equals(d.LeagueId, leagueId, StringComparison.Ordinal))
                    .OrderBy(d => d.TimestampUtcTicks)
                    .ThenBy(d => d.RunId, StringComparer.Ordinal)
                    .Select(MapDocToRunMetadata)
                    .ToArray();
            }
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
            var summaryKey = new CultRecordKey(ValhallaKeyEncoding.RunSummaryKey(verseId, leagueId, runId));
            var telemetryKey = new CultRecordKey(ValhallaKeyEncoding.RunTelemetryKey(verseId, leagueId, runId));
            ValhallaReplayDocument nextDoc = MapReplayToDoc(verseId, leagueId, runId, fixtureIndex, replay);
            lock (_commitLock)
            {
                _cache.PullAllBackingStoresAsync().GetAwaiter().GetResult();

                for (int attempt = 1; attempt <= MaxCommitAttempts; attempt++)
                {
                    ValhallaRunSummaryDocument? curSummary = _cache.Get<ValhallaRunSummaryDocument>(summaryKey);
                    ValhallaRunTelemetryDocument? curTelemetry = _cache.Get<ValhallaRunTelemetryDocument>(telemetryKey);
                    if ((curSummary == null) != (curTelemetry == null))
                    {
                        throw new InvalidDataException(
                            $"Run '{runId}' in ({verseId}, {leagueId}) has partial persisted state (summary={curSummary != null}, telemetry={curTelemetry != null}); refusing SaveReplay.");
                    }
                    if (curSummary != null && curTelemetry != null)
                    {
                        ValidateReplayAgainstStoredRun(curSummary, curTelemetry, fixtureIndex, replay);
                    }

                    ValhallaReplayDocument? existing = _cache.Get<ValhallaReplayDocument>(key);
                    if (existing != null)
                    {
                        if (ReplayContentEquals(existing, nextDoc))
                        {
                            return;
                        }
                        throw new InvalidOperationException(
                            $"Replay for run '{runId}' fixture {fixtureIndex} already exists in ({verseId}, {leagueId}) with different content; refusing to overwrite.");
                    }

                    bool committed;
                    try
                    {
                        committed = _cache.Commit(batch =>
                        {
                            batch.Expect(key, existing);
                            batch.Expect(summaryKey, curSummary);
                            batch.Expect(telemetryKey, curTelemetry);
                            batch.Upsert(nextDoc, new CultRecordHandle<ValhallaReplayDocument>(key));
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

                throw new InvalidOperationException($"SaveReplay lost race on '{key.Value}' after {MaxCommitAttempts} attempts.");
            }
        }

        private static void ValidateReplayAgainstStoredRun(
            ValhallaRunSummaryDocument summary,
            ValhallaRunTelemetryDocument telemetry,
            int fixtureIndex,
            ValhallaReplayEnvelope replay)
        {
            if (fixtureIndex >= summary.FixtureCount)
            {
                throw new InvalidOperationException(
                    $"Replay fixtureIndex {fixtureIndex} is out of range for run '{summary.RunId}' (FixtureCount={summary.FixtureCount}).");
            }

            ValhallaFixtureDto fx = telemetry.Fixtures.FirstOrDefault(f => f.FixtureIndex == fixtureIndex)
                ?? throw new InvalidOperationException(
                    $"Run '{summary.RunId}' telemetry does not contain fixture {fixtureIndex}.");

            if (!string.Equals(replay.VerseId, summary.VerseId, StringComparison.Ordinal) ||
                !string.Equals(replay.LeagueId, summary.LeagueId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Replay scope ({replay.VerseId}, {replay.LeagueId}) does not match stored run '{summary.RunId}' ({summary.VerseId}, {summary.LeagueId}).");
            }
            if (replay.Seed != fx.Seed)
            {
                throw new InvalidOperationException(
                    $"Replay Seed ({replay.Seed}) does not match stored fixture {fixtureIndex} Seed ({fx.Seed}).");
            }
            if (!string.Equals(replay.ScenarioId, fx.ScenarioId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Replay ScenarioId '{replay.ScenarioId}' does not match stored fixture {fixtureIndex} ScenarioId '{fx.ScenarioId}'.");
            }
            if ((int)replay.EndReason != fx.EndReason)
            {
                throw new InvalidOperationException(
                    $"Replay EndReason ({replay.EndReason}) does not match stored fixture {fixtureIndex} EndReason ({(MatchEndReason)fx.EndReason}).");
            }
            if (replay.TickCount != fx.TickCount)
            {
                throw new InvalidOperationException(
                    $"Replay TickCount ({replay.TickCount}) does not match stored fixture {fixtureIndex} TickCount ({fx.TickCount}).");
            }
            if (replay.FinalDigest != fx.FinalDigest)
            {
                throw new InvalidOperationException(
                    $"Replay FinalDigest ({replay.FinalDigest}) does not match stored fixture {fixtureIndex} FinalDigest ({fx.FinalDigest}).");
            }
            if (!string.Equals(replay.HostClass.ToString(), summary.HostClass, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Replay HostClass '{replay.HostClass}' does not match stored run '{summary.RunId}' HostClass '{summary.HostClass}'.");
            }

            IReadOnlyList<string> expectedBotIds = fx.SideBotIds != null
                ? fx.SideBotIds
                : fx.SideResults.OrderBy(sr => sr.SideId).Select(sr => sr.BotId).ToArray();
            if (replay.SideBotIds.Count != expectedBotIds.Count)
            {
                throw new InvalidOperationException(
                    $"Replay SideBotIds count ({replay.SideBotIds.Count}) does not match stored fixture {fixtureIndex} SideBotIds count ({expectedBotIds.Count}).");
            }
            for (int s = 0; s < expectedBotIds.Count; s++)
            {
                if (!string.Equals(replay.SideBotIds[s], expectedBotIds[s], StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"Replay SideBotIds[{s}] '{replay.SideBotIds[s]}' does not match stored fixture {fixtureIndex} SideBotIds[{s}] '{expectedBotIds[s]}'.");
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

            lock (_commitLock)
            {
                return _cache.GetAll<ValhallaReplayDocument>()
                    .Where(d => string.Equals(d.VerseId, verseId, StringComparison.Ordinal) &&
                                string.Equals(d.LeagueId, leagueId, StringComparison.Ordinal) &&
                                string.Equals(d.RunId, runId, StringComparison.Ordinal))
                    .Select(d => d.FixtureIndex)
                    .Distinct()
                    .OrderBy(idx => idx)
                    .ToArray();
            }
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
            lock (_commitLock)
            {
                return _cache.GetAll<ValhallaSubmissionDocument>()
                    .Where(d => string.Equals(d.VerseId, verseId, StringComparison.Ordinal) &&
                                string.Equals(d.LeagueId, leagueId, StringComparison.Ordinal))
                    .OrderBy(d => d.TimestampUtcTicks)
                    .ThenBy(d => d.SubmissionId, StringComparer.Ordinal)
                    .Select(MapDocToSubmission)
                    .ToArray();
            }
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
            if (!Enum.IsDefined(typeof(CompetitorStatus), d.Status))
            {
                throw new InvalidDataException($"LeaderboardEntry '{d.BotId}' has invalid CompetitorStatus {d.Status}.");
            }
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
            if (!Enum.IsDefined(typeof(BenchmarkTrack), doc.Track))
            {
                throw new InvalidDataException($"Run '{doc.RunId}' has invalid BenchmarkTrack {doc.Track}.");
            }
            if (!Enum.IsDefined(typeof(CpuBudgetPolicy), doc.CpuPolicy))
            {
                throw new InvalidDataException($"Run '{doc.RunId}' has invalid CpuBudgetPolicy {doc.CpuPolicy}.");
            }
            if (doc.RosterSides.Count < 1 || doc.RosterSides.Count > VerseRosterSpec.MaxSides)
            {
                throw new InvalidDataException($"Run '{doc.RunId}' has invalid RosterSides count {doc.RosterSides.Count}.");
            }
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

                var fixtureSides = new List<ValhallaSideSpecDto>(fx.Fixture.Sides.Length);
                for (int s = 0; s < fx.Fixture.Sides.Length; s++)
                {
                    string sideKey = s.ToString("D4", System.Globalization.CultureInfo.InvariantCulture);
                    fixtureSides.Add(new ValhallaSideSpecDto
                    {
                        ElementId = sideKey,
                        ElementKey = sideKey,
                        SideIndex = s,
                        RoleId = fx.Fixture.Sides[s].RoleId,
                        UnitCount = fx.Fixture.Sides[s].UnitCount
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
                    SideResults = slots,
                    SideBotIds = new List<string>(fx.Fixture.SideBotIds),
                    Sides = fixtureSides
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
            if (!Enum.IsDefined(typeof(BenchmarkTrack), d.Track))
            {
                throw new InvalidDataException($"Submission '{d.SubmissionId}' has invalid BenchmarkTrack {d.Track}.");
            }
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

        private ValhallaReplayEnvelope? GetReplayUnlocked(string verseId, string leagueId, string runId, int fixtureIndex)
        {
            var key = new CultRecordKey(ValhallaKeyEncoding.ReplayKey(verseId, leagueId, runId, fixtureIndex));
            ValhallaReplayDocument? doc = _cache.Get<ValhallaReplayDocument>(key);
            return doc == null ? null : ValhallaReplayEnvelope.Read(doc.EnvelopeBytes);
        }

        private BenchmarkRunResult ReconstructRunResult(
            ValhallaRunSummaryDocument summary,
            ValhallaRunTelemetryDocument telemetry,
            bool includeReplays)
        {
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
                if (!Enum.IsDefined(typeof(MatchEndReason), fDto.EndReason))
                {
                    throw new InvalidDataException($"Run '{summary.RunId}' fixture {fDto.FixtureIndex} has invalid MatchEndReason {fDto.EndReason}.");
                }

                string[] sideBotIds;
                SideSpec[] sideSpecs;
                SideMatchResult[] sideResults;

                if (fDto.SideBotIds != null)
                {
                    if (fDto.SideBotIds.Count != fDto.SideResults.Count ||
                        fDto.SideBotIds.Count != meta.Roster.SideCount)
                    {
                        throw new InvalidDataException(
                            $"Run '{summary.RunId}' fixture {fDto.FixtureIndex} persisted SideBotIds/SideResults count mismatch ({fDto.SideBotIds.Count}/{fDto.SideResults.Count} vs Roster.SideCount={meta.Roster.SideCount}).");
                    }
                    if (fDto.Sides != null && fDto.Sides.Count != fDto.SideResults.Count)
                    {
                        throw new InvalidDataException(
                            $"Run '{summary.RunId}' fixture {fDto.FixtureIndex} persisted Sides count ({fDto.Sides.Count}) != SideResults count ({fDto.SideResults.Count}).");
                    }

                    sideBotIds = new string[fDto.SideResults.Count];
                    sideSpecs = new SideSpec[fDto.SideResults.Count];
                    sideResults = new SideMatchResult[fDto.SideResults.Count];

                    for (int s = 0; s < fDto.SideResults.Count; s++)
                    {
                        ValhallaFixtureSlotDto slotDto = fDto.SideResults[s];
                        if (slotDto.SideId != s)
                        {
                            throw new InvalidDataException(
                                $"Run '{summary.RunId}' fixture {fDto.FixtureIndex} SideResults[{s}].SideId ({slotDto.SideId}) != {s}; refusing to heal reordered telemetry.");
                        }
                        string persistedBotId = fDto.SideBotIds[s];
                        if (!string.Equals(slotDto.BotId, persistedBotId, StringComparison.Ordinal))
                        {
                            throw new InvalidDataException(
                                $"Run '{summary.RunId}' fixture {fDto.FixtureIndex} SideResults[{s}].BotId '{slotDto.BotId}' != persisted SideBotIds[{s}] '{persistedBotId}'.");
                        }
                        if (fDto.Sides != null)
                        {
                            ValhallaSideSpecDto sideDto = fDto.Sides[s];
                            if (sideDto.SideIndex != s ||
                                !string.Equals(sideDto.RoleId, slotDto.RoleId, StringComparison.Ordinal) ||
                                sideDto.UnitCount != slotDto.UnitCount)
                            {
                                throw new InvalidDataException(
                                    $"Run '{summary.RunId}' fixture {fDto.FixtureIndex} Sides[{s}] does not match SideResults[{s}].");
                            }
                            sideSpecs[s] = new SideSpec(sideDto.RoleId, sideDto.UnitCount);
                        }
                        else
                        {
                            sideSpecs[s] = new SideSpec(slotDto.RoleId, slotDto.UnitCount);
                        }

                        sideBotIds[s] = persistedBotId;
                        sideResults[s] = MapSlotDtoToSideMatchResult(slotDto);
                    }
                }
                else
                {
                    if (fDto.Sides != null)
                    {
                        throw new InvalidDataException(
                            $"Run '{summary.RunId}' fixture {fDto.FixtureIndex} has persisted Sides without SideBotIds; refusing partial legacy fallback.");
                    }
                    if (fDto.SideResults.Count == 0)
                    {
                        throw new InvalidDataException($"Run '{summary.RunId}' fixture {fDto.FixtureIndex} has zero SideResults.");
                    }
                    ValhallaFixtureSlotDto[] orderedSlots = fDto.SideResults
                        .OrderBy(slot => slot.SideId)
                        .ToArray();
                    sideBotIds = new string[orderedSlots.Length];
                    sideSpecs = new SideSpec[orderedSlots.Length];
                    sideResults = new SideMatchResult[orderedSlots.Length];

                    for (int s = 0; s < orderedSlots.Length; s++)
                    {
                        ValhallaFixtureSlotDto slotDto = orderedSlots[s];
                        sideBotIds[s] = slotDto.BotId;
                        sideSpecs[s] = new SideSpec(slotDto.RoleId, slotDto.UnitCount);
                        sideResults[s] = MapSlotDtoToSideMatchResult(slotDto);
                    }
                }

                var fixture = new MatchFixture(
                    fDto.FixtureIndex,
                    fDto.ScenarioId,
                    fDto.Seed,
                    fDto.VariantTag,
                    sideSpecs,
                    sideBotIds);

                ValhallaReplayEnvelope? replay = includeReplays
                    ? GetReplayUnlocked(summary.VerseId, summary.LeagueId, summary.RunId, fDto.FixtureIndex)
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

        private static SideMatchResult MapSlotDtoToSideMatchResult(ValhallaFixtureSlotDto slotDto)
        {
            var metrics = new Dictionary<string, double>(slotDto.Metrics.Count, StringComparer.Ordinal);
            for (int mk = 0; mk < slotDto.Metrics.Count; mk++)
            {
                ValhallaMetricEntryDto mEntry = slotDto.Metrics[mk];
                metrics[mEntry.Key] = mEntry.Value;
            }

            return new SideMatchResult(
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

        private static void ValidateSlotAgainstEvalRun(
            ChampionSlot slot,
            BenchmarkRunMetadata evalMeta,
            LeaderboardEntry evalEntry,
            string evalRunId)
        {
            if (!evalMeta.HostClass.Equals(slot.HostClass))
            {
                throw new InvalidOperationException(
                    $"EvalRun '{evalRunId}' HostClass '{evalMeta.HostClass}' != ChampionSlot HostClass '{slot.HostClass}'.");
            }
            if (evalMeta.VerseRev != slot.VerseRev)
            {
                throw new InvalidOperationException(
                    $"EvalRun '{evalRunId}' VerseRev {evalMeta.VerseRev} != ChampionSlot VerseRev {slot.VerseRev}.");
            }
            if (!string.Equals(evalMeta.CodeRev, slot.CodeRev, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"EvalRun '{evalRunId}' CodeRev '{evalMeta.CodeRev}' != ChampionSlot CodeRev '{slot.CodeRev}'.");
            }
            if (!string.Equals(evalMeta.CatalogRev, slot.CatalogRev, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"EvalRun '{evalRunId}' CatalogRev '{evalMeta.CatalogRev}' != ChampionSlot CatalogRev '{slot.CatalogRev}'.");
            }
            if (!string.Equals(evalMeta.OntologyDigest, slot.OntologyDigest, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"EvalRun '{evalRunId}' OntologyDigest '{evalMeta.OntologyDigest}' != ChampionSlot OntologyDigest '{slot.OntologyDigest}'.");
            }
            if (!string.Equals(evalEntry.ArchitectureId, slot.ArchitectureId, StringComparison.Ordinal) ||
                !string.Equals(evalEntry.StrategyId, slot.StrategyId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"EvalRun '{evalRunId}' entry '{slot.BotId}' lineage ({evalEntry.ArchitectureId}, {evalEntry.StrategyId}) != ChampionSlot ({slot.ArchitectureId}, {slot.StrategyId}).");
            }
            if (!string.Equals(evalEntry.SourceSha256, slot.SourceSha256, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"EvalRun '{evalRunId}' entry '{slot.BotId}' SourceSha256 '{evalEntry.SourceSha256}' != ChampionSlot SourceSha256 '{slot.SourceSha256}'.");
            }
            if (evalEntry.SourceKind == SubmissionKind.PolicyDsl && string.IsNullOrWhiteSpace(slot.OntologyDigest))
            {
                throw new InvalidOperationException(
                    $"ChampionSlot for PolicyDsl bot '{slot.BotId}' must specify a non-empty OntologyDigest.");
            }
            if (Math.Abs(slot.ConservativeScore - evalEntry.ConservativeScore) > 1e-6 ||
                Math.Abs(slot.Elo - evalEntry.Elo) > 1e-6 ||
                Math.Abs(slot.Mu - evalEntry.Mu) > 1e-6 ||
                Math.Abs(slot.Sigma - evalEntry.Sigma) > 1e-6)
            {
                throw new InvalidOperationException(
                    $"ChampionSlot ratings (ConservativeScore={slot.ConservativeScore}, Elo={slot.Elo}, Mu={slot.Mu}, Sigma={slot.Sigma}) " +
                    $"do not match EvalRun '{evalRunId}' entry '{slot.BotId}' ratings (ConservativeScore={evalEntry.ConservativeScore}, Elo={evalEntry.Elo}, Mu={evalEntry.Mu}, Sigma={evalEntry.Sigma}).");
            }
        }

        private static void ValidateCandidateProvenance(
            ValhallaCandidateDocument? candDoc,
            string botId,
            string architectureId,
            string strategyId,
            string sourceSha256,
            string ontologyDigest,
            SubmissionKind expectedKind,
            bool requireRegisteredForNonBuiltIn,
            string context)
        {
            if (candDoc == null)
            {
                if (requireRegisteredForNonBuiltIn && expectedKind != SubmissionKind.BuiltIn)
                {
                    throw new InvalidOperationException(
                        $"{context}: candidate '{botId}' ({expectedKind}) must be registered via SaveCandidate.");
                }
                return;
            }

            SubmissionKind candKind = ValidatePersistedSubmissionKind(candDoc.SourceKind, $"Candidate '{botId}'");
            if (candKind != expectedKind)
            {
                throw new InvalidOperationException(
                    $"{context}: Candidate '{botId}' SourceKind {candKind} != expected {expectedKind}.");
            }
            if (!string.Equals(candDoc.SourceSha256, sourceSha256, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"{context}: Candidate '{botId}' SourceSha256 '{candDoc.SourceSha256}' != '{sourceSha256}'.");
            }
            if (!string.Equals(candDoc.ArchitectureId, architectureId, StringComparison.Ordinal) ||
                !string.Equals(candDoc.StrategyId, strategyId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"{context}: Candidate '{botId}' lineage ({candDoc.ArchitectureId}, {candDoc.StrategyId}) != ({architectureId}, {strategyId}).");
            }
            if (candKind == SubmissionKind.PolicyDsl)
            {
                if (string.IsNullOrWhiteSpace(candDoc.OntologyDigest))
                {
                    throw new InvalidOperationException(
                        $"{context}: Candidate '{botId}' (PolicyDsl) has empty OntologyDigest.");
                }
                if (string.IsNullOrWhiteSpace(ontologyDigest))
                {
                    throw new InvalidOperationException(
                        $"{context}: OntologyDigest must be non-empty for PolicyDsl candidate '{botId}'.");
                }
                if (!string.Equals(candDoc.OntologyDigest, ontologyDigest, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"{context}: Candidate '{botId}' OntologyDigest '{candDoc.OntologyDigest}' != '{ontologyDigest}'.");
                }
            }
            else if (!string.IsNullOrWhiteSpace(candDoc.OntologyDigest) &&
                     !string.Equals(candDoc.OntologyDigest, ontologyDigest, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"{context}: Candidate '{botId}' OntologyDigest '{candDoc.OntologyDigest}' != '{ontologyDigest}'.");
            }
        }

        private static void ValidateRunForSave(BenchmarkRunResult result)
        {
            BenchmarkRunMetadata m = result.Metadata;
            if (!Enum.IsDefined(typeof(BenchmarkTrack), m.Track))
            {
                throw new ArgumentOutOfRangeException(nameof(result), "Metadata.Track is invalid.");
            }
            if (!Enum.IsDefined(typeof(CpuBudgetPolicy), m.CpuPolicy))
            {
                throw new ArgumentOutOfRangeException(nameof(result), "Metadata.CpuPolicy is invalid.");
            }
            if (m.FixtureCount != result.Fixtures.Count)
            {
                throw new ArgumentException(
                    $"Metadata.FixtureCount ({m.FixtureCount}) != Fixtures.Count ({result.Fixtures.Count}).",
                    nameof(result));
            }

            var lbByBot = new Dictionary<string, LeaderboardEntry>(result.Leaderboard.Count, StringComparer.Ordinal);
            for (int i = 0; i < result.Leaderboard.Count; i++)
            {
                LeaderboardEntry entry = result.Leaderboard[i]
                    ?? throw new ArgumentException($"Leaderboard[{i}] cannot be null.", nameof(result));
                if (string.IsNullOrWhiteSpace(entry.BotId))
                {
                    throw new ArgumentException($"Leaderboard[{i}].BotId cannot be null or whitespace.", nameof(result));
                }
                if (!lbByBot.TryAdd(entry.BotId, entry))
                {
                    throw new ArgumentException($"Leaderboard contains duplicate BotId '{entry.BotId}'.", nameof(result));
                }
                if (!Enum.IsDefined(typeof(CompetitorStatus), entry.Status))
                {
                    throw new ArgumentException($"Leaderboard '{entry.BotId}' has invalid Status {entry.Status}.", nameof(result));
                }
                if (!Enum.IsDefined(typeof(SubmissionKind), entry.SourceKind))
                {
                    throw new ArgumentException($"Leaderboard '{entry.BotId}' has invalid SourceKind {entry.SourceKind}.", nameof(result));
                }
                if (!ValhallaReplayEnvelope.IsValidSha256Hex(entry.SourceSha256))
                {
                    throw new ArgumentException($"Leaderboard '{entry.BotId}' has invalid SourceSha256.", nameof(result));
                }
                if (!double.IsFinite(entry.AvgCpuMs) || entry.AvgCpuMs < 0.0 ||
                    !double.IsFinite(entry.MaxCpuMs) || entry.MaxCpuMs < 0.0 ||
                    !double.IsFinite(entry.ConservativeScore) || !double.IsFinite(entry.Elo) ||
                    !double.IsFinite(entry.Mu) || !double.IsFinite(entry.Sigma) || entry.Sigma <= 0.0)
                {
                    throw new ArgumentException($"Leaderboard '{entry.BotId}' has non-finite or invalid ratings/CPU metrics.", nameof(result));
                }
            }

            if (result.SubmissionHashesByBotId.Count != lbByBot.Count)
            {
                throw new ArgumentException(
                    $"SubmissionHashesByBotId count ({result.SubmissionHashesByBotId.Count}) != Leaderboard count ({lbByBot.Count}).",
                    nameof(result));
            }
            foreach (KeyValuePair<string, LeaderboardEntry> kvp in lbByBot)
            {
                if (!result.SubmissionHashesByBotId.TryGetValue(kvp.Key, out string? sha) ||
                    !ValhallaReplayEnvelope.IsValidSha256Hex(sha) ||
                    !string.Equals(sha, kvp.Value.SourceSha256, StringComparison.Ordinal))
                {
                    throw new ArgumentException(
                        $"SubmissionHashesByBotId entry for '{kvp.Key}' is missing or does not match Leaderboard SourceSha256.",
                        nameof(result));
                }
            }

            var derivedByBot = new Dictionary<string, DerivedSaveBotStats>(lbByBot.Count, StringComparer.Ordinal);
            var seenFixtures = new bool[result.Fixtures.Count];
            for (int i = 0; i < result.Fixtures.Count; i++)
            {
                MatchFixtureResult fx = result.Fixtures[i]
                    ?? throw new ArgumentException($"Fixtures[{i}] cannot be null.", nameof(result));
                int fxIdx = fx.Fixture.FixtureIndex;
                if ((uint)fxIdx >= (uint)result.Fixtures.Count)
                {
                    throw new ArgumentException($"FixtureIndex {fxIdx} is outside contiguous range [0, {result.Fixtures.Count - 1}].", nameof(result));
                }
                if (seenFixtures[fxIdx])
                {
                    throw new ArgumentException($"Duplicate FixtureIndex {fxIdx} in Fixtures.", nameof(result));
                }
                seenFixtures[fxIdx] = true;

                if (!Enum.IsDefined(typeof(MatchEndReason), fx.EndReason))
                {
                    throw new ArgumentException($"Fixture {fxIdx} has invalid EndReason {fx.EndReason}.", nameof(result));
                }
                if (!double.IsFinite(fx.SimTime) || fx.SimTime < 0.0 || fx.TickCount < 0)
                {
                    throw new ArgumentException($"Fixture {fxIdx} has invalid SimTime or TickCount.", nameof(result));
                }
                if (fx.Fixture.Sides.Length != m.Roster.SideCount ||
                    fx.Fixture.SideBotIds.Length != m.Roster.SideCount ||
                    fx.SideResults.Count != m.Roster.SideCount)
                {
                    throw new ArgumentException(
                        $"Fixture {fxIdx} side count mismatch against Metadata.Roster.SideCount ({m.Roster.SideCount}).",
                        nameof(result));
                }

                for (int s = 0; s < m.Roster.SideCount; s++)
                {
                    if (!fx.Fixture.Sides[s].Equals(m.Roster.Sides[s]))
                    {
                        throw new ArgumentException(
                            $"Fixture {fxIdx} Sides[{s}] does not match Metadata.Roster.Sides[{s}].",
                            nameof(result));
                    }
                    if (string.IsNullOrWhiteSpace(fx.Fixture.SideBotIds[s]))
                    {
                        throw new ArgumentException(
                            $"Fixture {fxIdx} SideBotIds[{s}] cannot be null or whitespace.",
                            nameof(result));
                    }
                }

                var seenSides = new bool[m.Roster.SideCount];
                bool hasSideFault = false;
                for (int s = 0; s < fx.SideResults.Count; s++)
                {
                    SideMatchResult sr = fx.SideResults[s]
                        ?? throw new ArgumentException($"Fixture {fxIdx} SideResults[{s}] cannot be null.", nameof(result));
                    if ((uint)sr.SideId >= (uint)m.Roster.SideCount)
                    {
                        throw new ArgumentException($"Fixture {fxIdx} SideResults[{s}].SideId ({sr.SideId}) is out of range.", nameof(result));
                    }
                    if (seenSides[sr.SideId])
                    {
                        throw new ArgumentException($"Fixture {fxIdx} contains duplicate SideId {sr.SideId}.", nameof(result));
                    }
                    seenSides[sr.SideId] = true;

                    if (!string.Equals(sr.BotId, fx.Fixture.SideBotIds[sr.SideId], StringComparison.Ordinal))
                    {
                        throw new ArgumentException(
                            $"Fixture {fxIdx} SideResults[{s}].BotId '{sr.BotId}' != Fixture.SideBotIds[{sr.SideId}] '{fx.Fixture.SideBotIds[sr.SideId]}'.",
                            nameof(result));
                    }
                    if (!string.Equals(sr.RoleId, fx.Fixture.Sides[sr.SideId].RoleId, StringComparison.Ordinal) ||
                        sr.UnitCount != fx.Fixture.Sides[sr.SideId].UnitCount)
                    {
                        throw new ArgumentException(
                            $"Fixture {fxIdx} SideResults[{s}] role/unit count does not match Fixture.Sides[{sr.SideId}].",
                            nameof(result));
                    }
                    if (sr.DecisionStopwatchTicks < 0 || sr.DecisionCalls < 0 ||
                        sr.PostWarmupDecisionStopwatchTicks < 0 || sr.PostWarmupDecisionCalls < 0 ||
                        sr.PostWarmupDecisionCalls > sr.DecisionCalls ||
                        sr.PostWarmupDecisionStopwatchTicks > sr.DecisionStopwatchTicks ||
                        (sr.PostWarmupDecisionCalls == 0 && sr.PostWarmupDecisionStopwatchTicks > 0) ||
                        !double.IsFinite(sr.MaxDecisionMs) || sr.MaxDecisionMs < 0.0)
                    {
                        throw new ArgumentException($"Fixture {fxIdx} SideResults[{s}] has invalid negative, non-finite, or inconsistent CPU telemetry.", nameof(result));
                    }
                    if (m.CpuWarmupCalls == 0 &&
                        (sr.PostWarmupDecisionCalls != sr.DecisionCalls ||
                         sr.PostWarmupDecisionStopwatchTicks != sr.DecisionStopwatchTicks))
                    {
                        throw new ArgumentException(
                            $"Fixture {fxIdx} SideResults[{s}] post-warmup telemetry ({sr.PostWarmupDecisionCalls}/{sr.PostWarmupDecisionStopwatchTicks}) does not match total telemetry ({sr.DecisionCalls}/{sr.DecisionStopwatchTicks}) when CpuWarmupCalls == 0.",
                            nameof(result));
                    }
                    if (m.CpuWarmupCalls > 0 &&
                        sr.PostWarmupDecisionCalls != Math.Max(0L, sr.DecisionCalls - m.CpuWarmupCalls))
                    {
                        throw new ArgumentException(
                            $"Fixture {fxIdx} SideResults[{s}] PostWarmupDecisionCalls ({sr.PostWarmupDecisionCalls}) does not match DecisionCalls - CpuWarmupCalls ({Math.Max(0L, sr.DecisionCalls - m.CpuWarmupCalls)}).",
                            nameof(result));
                    }
                    if (sr.Faulted)
                    {
                        hasSideFault = true;
                    }
                }

                if (fx.Replay != null)
                {
                    ValhallaReplayEnvelope r = fx.Replay;
                    if (!string.Equals(r.VerseId, m.VerseId, StringComparison.Ordinal) ||
                        !string.Equals(r.LeagueId, m.LeagueId, StringComparison.Ordinal))
                    {
                        throw new ArgumentException(
                            $"Fixture {fxIdx} replay VerseId/LeagueId does not match run scope.",
                            nameof(result));
                    }
                    if (r.EndReason != fx.EndReason)
                    {
                        throw new ArgumentException($"Fixture {fxIdx} replay EndReason ({r.EndReason}) != fixture EndReason ({fx.EndReason}).", nameof(result));
                    }
                    if (r.Seed != fx.Fixture.Seed)
                    {
                        throw new ArgumentException($"Fixture {fxIdx} replay Seed ({r.Seed}) != fixture Seed ({fx.Fixture.Seed}).", nameof(result));
                    }
                    if (!string.Equals(r.ScenarioId, fx.Fixture.ScenarioId, StringComparison.Ordinal))
                    {
                        throw new ArgumentException($"Fixture {fxIdx} replay ScenarioId '{r.ScenarioId}' != fixture ScenarioId '{fx.Fixture.ScenarioId}'.", nameof(result));
                    }
                    if (r.TickCount != fx.TickCount)
                    {
                        throw new ArgumentException($"Fixture {fxIdx} replay TickCount ({r.TickCount}) != fixture TickCount ({fx.TickCount}).", nameof(result));
                    }
                    if (r.FinalDigest != fx.FinalDigest)
                    {
                        throw new ArgumentException($"Fixture {fxIdx} replay FinalDigest ({r.FinalDigest}) != fixture FinalDigest ({fx.FinalDigest}).", nameof(result));
                    }
                    if (!r.HostClass.Equals(m.HostClass))
                    {
                        throw new ArgumentException($"Fixture {fxIdx} replay HostClass '{r.HostClass}' != Metadata.HostClass '{m.HostClass}'.", nameof(result));
                    }
                    if (r.SideBotIds.Count != fx.Fixture.SideBotIds.Length)
                    {
                        throw new ArgumentException($"Fixture {fxIdx} replay SideBotIds count ({r.SideBotIds.Count}) != fixture SideBotIds count ({fx.Fixture.SideBotIds.Length}).", nameof(result));
                    }
                    for (int s = 0; s < r.SideBotIds.Count; s++)
                    {
                        if (!string.Equals(r.SideBotIds[s], fx.Fixture.SideBotIds[s], StringComparison.Ordinal))
                        {
                            throw new ArgumentException($"Fixture {fxIdx} replay SideBotIds[{s}] '{r.SideBotIds[s]}' != fixture SideBotIds[{s}] '{fx.Fixture.SideBotIds[s]}'.", nameof(result));
                        }
                    }
                }

                bool isRated = (fx.EndReason == MatchEndReason.Completed || fx.EndReason == MatchEndReason.Timeout) &&
                               !fx.HasCpuForfeit &&
                               !hasSideFault &&
                               fx.TickCount > 0;
                int minRank = int.MaxValue;
                int minRankCount = 0;
                if (isRated)
                {
                    for (int s = 0; s < fx.SideResults.Count; s++)
                    {
                        int rank = fx.SideResults[s].Rank;
                        if (rank < minRank)
                        {
                            minRank = rank;
                            minRankCount = 1;
                        }
                        else if (rank == minRank)
                        {
                            minRankCount++;
                        }
                    }
                }

                for (int s = 0; s < fx.SideResults.Count; s++)
                {
                    SideMatchResult sr = fx.SideResults[s];
                    if (!derivedByBot.TryGetValue(sr.BotId, out DerivedSaveBotStats? d))
                    {
                        d = new DerivedSaveBotStats();
                        derivedByBot[sr.BotId] = d;
                    }
                    d.Matches++;
                    if (isRated)
                    {
                        if (sr.Rank == minRank)
                        {
                            if (minRankCount == 1) d.Wins++;
                            else d.Draws++;
                        }
                        else
                        {
                            d.Losses++;
                        }
                    }
                    if (sr.Disqualified) d.Disqualified++;
                    if (sr.Faulted) d.Faulted++;
                    try
                    {
                        checked
                        {
                            d.DecisionStopwatchTicks += sr.DecisionStopwatchTicks;
                            d.DecisionCalls += sr.DecisionCalls;
                        }
                    }
                    catch (OverflowException ex)
                    {
                        throw new ArgumentException($"Fixture {fxIdx} SideResults[{s}] CPU telemetry caused 64-bit integer overflow.", nameof(result), ex);
                    }
                    if (sr.MaxDecisionMs > d.MaxCpuMs)
                    {
                        d.MaxCpuMs = sr.MaxDecisionMs;
                    }
                    d.RoleCounts.TryGetValue(sr.RoleId, out int rc);
                    d.RoleCounts[sr.RoleId] = rc + 1;
                }
            }

            foreach (string botId in derivedByBot.Keys)
            {
                if (!lbByBot.ContainsKey(botId))
                {
                    throw new ArgumentException($"Fixture participant '{botId}' is missing from Leaderboard.", nameof(result));
                }
            }

            foreach (KeyValuePair<string, LeaderboardEntry> kvp in lbByBot)
            {
                LeaderboardEntry entry = kvp.Value;
                if (derivedByBot.TryGetValue(kvp.Key, out DerivedSaveBotStats? d))
                {
                    if (entry.Matches != d.Matches ||
                        entry.Wins != d.Wins ||
                        entry.Losses != d.Losses ||
                        entry.Draws != d.Draws ||
                        entry.Disqualified != d.Disqualified ||
                        entry.Faulted != d.Faulted ||
                        entry.DecisionCalls != d.DecisionCalls ||
                        !RoleCountsEqual(entry.RoleCounts, d.RoleCounts))
                    {
                        throw new ArgumentException(
                            $"Leaderboard '{entry.BotId}' summary counts do not match derived fixture telemetry.",
                            nameof(result));
                    }

                    double expectedAvgCpuMs = d.DecisionCalls > 0
                        ? (d.DecisionStopwatchTicks * 1000.0 / Stopwatch.Frequency) / d.DecisionCalls
                        : 0.0;
                    if (Math.Abs(entry.AvgCpuMs - expectedAvgCpuMs) > 1e-6 ||
                        Math.Abs(entry.MaxCpuMs - d.MaxCpuMs) > 1e-6)
                    {
                        throw new ArgumentException(
                            $"Leaderboard '{entry.BotId}' CPU telemetry (Avg={entry.AvgCpuMs}, Max={entry.MaxCpuMs}) does not match derived fixture telemetry (Avg={expectedAvgCpuMs}, Max={d.MaxCpuMs}).",
                            nameof(result));
                    }
                }
                else if (entry.Matches != 0 || entry.Wins != 0 || entry.Losses != 0 || entry.Draws != 0 ||
                         entry.Disqualified != 0 || entry.Faulted != 0 || entry.DecisionCalls != 0 ||
                         entry.RoleCounts.Count != 0 || entry.AvgCpuMs != 0.0 || entry.MaxCpuMs != 0.0)
                {
                    throw new ArgumentException(
                        $"Leaderboard '{entry.BotId}' reports non-zero telemetry with zero fixture appearances.",
                        nameof(result));
                }
            }
        }

        private static bool RoleCountsEqual(IReadOnlyDictionary<string, int> a, IReadOnlyDictionary<string, int> b)
        {
            if (a.Count != b.Count) return false;
            foreach (KeyValuePair<string, int> kvp in a)
            {
                if (!b.TryGetValue(kvp.Key, out int val) || val != kvp.Value)
                {
                    return false;
                }
            }
            return true;
        }

        private sealed class DerivedSaveBotStats
        {
            public int Matches;
            public int Wins;
            public int Losses;
            public int Draws;
            public int Disqualified;
            public int Faulted;
            public long DecisionStopwatchTicks;
            public long DecisionCalls;
            public double MaxCpuMs;
            public readonly Dictionary<string, int> RoleCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        }
    }
}
