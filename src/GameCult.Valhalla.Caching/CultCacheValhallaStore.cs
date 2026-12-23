using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using GameCult.Caching;
using GameCult.Caching.MessagePack;

namespace GameCult.Valhalla.Caching
{
    /// <summary>
    /// CultCache v4 directory-store implementation of <see cref="IValhallaStore"/> backed by MessagePack records.
    /// </summary>
    public sealed class CultCacheValhallaStore : IValhallaStore, IDisposable
    {
        private readonly CultCache _cache;
        private readonly bool _readOnly;
        private bool _disposed;

        /// <summary>
        /// Opens or creates a Valhalla CultCache directory store (<c>valhalla.cc</c> + <c>valhalla.cc.records/</c>)
        /// inside <paramref name="directoryPath"/>.
        /// </summary>
        public CultCacheValhallaStore(string directoryPath, bool readOnly = false)
        {
            if (string.IsNullOrWhiteSpace(directoryPath))
            {
                throw new ArgumentException("Directory path cannot be null or whitespace.", nameof(directoryPath));
            }

            DirectoryPath = Path.GetFullPath(directoryPath);
            StoreFilePath = Path.Combine(DirectoryPath, "valhalla.cc");
            _readOnly = readOnly;

            CultDocumentRegistry registry = CultDocumentRegistry.ForTypes(new[]
            {
                typeof(ValhallaChampionDocument),
                typeof(ValhallaCandidateDocument),
                typeof(ValhallaHypothesisDocument),
                typeof(ValhallaRunDocument),
                typeof(ValhallaReplayDocument),
                typeof(ValhallaSubmissionDocument)
            });

            _cache = CultCacheMessagePack.Create(StoreFilePath, new CultCacheOpenOptions
            {
                Registry = registry,
                UseDirectoryStore = true,
                ReadOnly = readOnly,
                FlushOnDispose = false,
                StoreFlushOnDispose = false
            });
        }

        /// <summary>Resolved directory path containing <c>valhalla.cc</c>.</summary>
        public string DirectoryPath { get; }

        /// <summary>Resolved manifest file path (<c>valhalla.cc</c>).</summary>
        public string StoreFilePath { get; }

        /// <summary>True when opened in read-only mode.</summary>
        public bool IsReadOnly => _readOnly;

        /// <inheritdoc />
        public void SaveChampion(ChampionSlot champion)
        {
            ThrowIfDisposed();
            ThrowIfReadOnly();
            if (champion == null) throw new ArgumentNullException(nameof(champion));

            ValhallaChampionDocument doc = ToDocument(champion);
            CultRecordKey key = ValhallaRecordKeys.Champion(champion.VerseId, champion.SlotKey);
            _cache.UpsertAsync(doc, new CultRecordHandle<ValhallaChampionDocument>(key)).GetAwaiter().GetResult();
            _cache.FlushAllBackingStores();
        }

        /// <inheritdoc />
        public LeagueRosterState GetRoster(string verseId)
        {
            ThrowIfDisposed();
            RequireId(verseId, nameof(verseId));

            var champions = new Dictionary<string, ChampionSlot>(StringComparer.Ordinal);
            string latestUtc = string.Empty;

            foreach (ValhallaChampionDocument doc in _cache.GetAll<ValhallaChampionDocument>())
            {
                if (!string.Equals(doc.VerseId, verseId, StringComparison.Ordinal))
                {
                    continue;
                }
                ChampionSlot slot = FromDocument(doc);
                champions[slot.SlotKey] = slot;
                if (string.CompareOrdinal(slot.PromotedUtc, latestUtc) > 0)
                {
                    latestUtc = slot.PromotedUtc;
                }
            }

            return new LeagueRosterState(verseId, schemaVersion: 1, updatedUtc: latestUtc, champions: champions);
        }

        /// <inheritdoc />
        public bool TryPromoteChampion(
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
            string? nowUtc = null)
        {
            ThrowIfDisposed();
            ThrowIfReadOnly();
            if (candidate == null) throw new ArgumentNullException(nameof(candidate));
            if (evalRun == null) throw new ArgumentNullException(nameof(evalRun));

            string timestamp = string.IsNullOrWhiteSpace(nowUtc)
                ? DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)
                : nowUtc!;
            string resolvedEvalRunId = string.IsNullOrWhiteSpace(evalRunId)
                ? evalRun.Metadata.RunId
                : evalRunId!;

            CultRecordKey key = ValhallaRecordKeys.Champion(candidate.VerseId, candidate.SlotKey);
            PromotionVerdict? captured = null;

            CultUpdateResult<ValhallaChampionDocument> result = _cache.Update<ValhallaChampionDocument>(key, current =>
            {
                if (current == null)
                {
                    captured = new PromotionVerdict(
                        verseId: candidate.VerseId,
                        promoted: false,
                        slotKey: candidate.SlotKey,
                        candidateBotId: candidate.BotId,
                        incumbentBotId: string.Empty,
                        suite: suite,
                        strictCpu: strictCpu,
                        minLift: minLift,
                        candidateConservativeScore: double.NegativeInfinity,
                        incumbentConservativeScore: double.NegativeInfinity,
                        conservativeLift: double.NegativeInfinity,
                        candidateElo: 0.0,
                        incumbentElo: 0.0,
                        candidateMatches: 0,
                        disqualified: true,
                        reason: $"No incumbent champion registered for slot '{candidate.SlotKey}' in verse '{candidate.VerseId}'.");
                    return null;
                }

                ChampionSlot incumbent = FromDocument(current);
                PromotionVerdict v = PromotionGate.Evaluate(
                    candidate,
                    incumbent,
                    evalRun,
                    suite,
                    strictCpu,
                    minLift,
                    minMatches,
                    requiredScenarioIds,
                    minCompletionRate);
                captured = v;

                if (!v.Promoted)
                {
                    return null;
                }

                LeaderboardEntry? candEntry = null;
                for (int i = 0; i < evalRun.Leaderboard.Count; i++)
                {
                    if (string.Equals(evalRun.Leaderboard[i].BotId, candidate.BotId, StringComparison.Ordinal))
                    {
                        candEntry = evalRun.Leaderboard[i];
                        break;
                    }
                }
                if (candEntry == null)
                {
                    return null;
                }

                var newHistory = new ValhallaChampionHistoryDto[current.History.Length + 1];
                Array.Copy(current.History, newHistory, current.History.Length);
                newHistory[current.History.Length] = new ValhallaChampionHistoryDto
                {
                    BotId = incumbent.BotId,
                    ArchitectureId = incumbent.ArchitectureId,
                    StrategyId = incumbent.StrategyId,
                    SourceKind = (int)incumbent.SourceKind,
                    SourceSha256 = incumbent.SourceSha256,
                    SourcePayload = incumbent.SourcePayload,
                    PromotedUtc = incumbent.PromotedUtc,
                    ReplacedUtc = timestamp,
                    EvalRunId = incumbent.EvalRunId,
                    ConservativeScore = incumbent.ConservativeScore,
                    Elo = incumbent.Elo,
                    Mu = incumbent.Mu,
                    Sigma = incumbent.Sigma
                };

                return new ValhallaChampionDocument
                {
                    VerseId = candidate.VerseId,
                    SlotKey = candidate.SlotKey,
                    ArchitectureId = candidate.ArchitectureId,
                    StrategyId = candidate.StrategyId,
                    BotId = candidate.BotId,
                    SourceKind = (int)candidate.SourceKind,
                    SourceSha256 = candidate.SourceSha256,
                    SourcePayload = candidate.SourcePayload,
                    PromotedUtc = timestamp,
                    EvalRunId = resolvedEvalRunId,
                    ConservativeScore = candEntry.ConservativeScore,
                    Elo = candEntry.Elo,
                    Mu = candEntry.Mu,
                    Sigma = candEntry.Sigma,
                    History = newHistory
                };
            });

            if (result.Outcome == CultUpdateOutcome.LostRace)
            {
                throw new InvalidOperationException(
                    $"Lost CAS race updating champion slot '{candidate.SlotKey}' in verse '{candidate.VerseId}'.");
            }

            verdict = captured ?? throw new InvalidOperationException("PromotionGate did not produce a verdict.");
            return result.Outcome == CultUpdateOutcome.Updated && verdict.Promoted;
        }

        /// <inheritdoc />
        public void SaveCandidate(BotCandidateSpec candidate)
        {
            ThrowIfDisposed();
            ThrowIfReadOnly();
            if (candidate == null) throw new ArgumentNullException(nameof(candidate));

            CultRecordKey key = ValhallaRecordKeys.Candidate(candidate.VerseId, candidate.BotId);
            ValhallaCandidateDocument? existing = _cache.Get<ValhallaCandidateDocument>(key);
            if (existing != null)
            {
                if (string.Equals(existing.SourceSha256, candidate.SourceSha256, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
                throw new InvalidOperationException(
                    $"Candidate '{candidate.BotId}' in verse '{candidate.VerseId}' already exists with hash '{existing.SourceSha256}', cannot overwrite with '{candidate.SourceSha256}'.");
            }

            var doc = new ValhallaCandidateDocument
            {
                VerseId = candidate.VerseId,
                BotId = candidate.BotId,
                ArchitectureId = candidate.ArchitectureId,
                StrategyId = candidate.StrategyId,
                SlotKey = candidate.SlotKey,
                SourceKind = (int)candidate.SourceKind,
                SourceSha256 = candidate.SourceSha256,
                SourcePayload = candidate.SourcePayload,
                ParentChampionId = candidate.ParentChampionId,
                Hypothesis = candidate.Hypothesis,
                AuthorAgent = candidate.AuthorAgent,
                CreatedUtc = candidate.CreatedUtc
            };

            _cache.UpsertAsync(doc, new CultRecordHandle<ValhallaCandidateDocument>(key)).GetAwaiter().GetResult();
            _cache.FlushAllBackingStores();
        }

        /// <inheritdoc />
        public BotCandidateSpec? GetCandidate(string verseId, string botId)
        {
            ThrowIfDisposed();
            RequireId(verseId, nameof(verseId));
            RequireId(botId, nameof(botId));

            CultRecordKey key = ValhallaRecordKeys.Candidate(verseId, botId);
            ValhallaCandidateDocument? doc = _cache.Get<ValhallaCandidateDocument>(key);
            if (doc == null || !string.Equals(doc.VerseId, verseId, StringComparison.Ordinal))
            {
                return null;
            }
            return FromDocument(doc);
        }

        /// <inheritdoc />
        public IReadOnlyList<BotCandidateSpec> ListCandidates(string verseId)
        {
            ThrowIfDisposed();
            RequireId(verseId, nameof(verseId));

            var list = new List<BotCandidateSpec>();
            foreach (ValhallaCandidateDocument doc in _cache.GetAll<ValhallaCandidateDocument>())
            {
                if (string.Equals(doc.VerseId, verseId, StringComparison.Ordinal))
                {
                    list.Add(FromDocument(doc));
                }
            }
            list.Sort(static (a, b) => string.CompareOrdinal(a.BotId, b.BotId));
            return list;
        }

        /// <inheritdoc />
        public void AppendHypothesis(HypothesisRecord record)
        {
            ThrowIfDisposed();
            ThrowIfReadOnly();
            if (record == null) throw new ArgumentNullException(nameof(record));

            CultRecordKey key = ValhallaRecordKeys.Hypothesis(record.VerseId, record.HypothesisId);
            if (_cache.Get<ValhallaHypothesisDocument>(key) != null)
            {
                throw new InvalidOperationException(
                    $"Hypothesis '{record.HypothesisId}' already exists in verse '{record.VerseId}'.");
            }

            var doc = new ValhallaHypothesisDocument
            {
                VerseId = record.VerseId,
                HypothesisId = record.HypothesisId,
                TimestampUtc = record.TimestampUtc,
                AuthorAgent = record.AuthorAgent,
                SlotKey = record.SlotKey,
                CandidateBotId = record.CandidateBotId,
                ParentChampionId = record.ParentChampionId,
                Hypothesis = record.Hypothesis,
                Status = record.Status,
                DevRunId = record.DevRunId,
                EvalRunId = record.EvalRunId,
                CandidateConservativeScore = record.CandidateConservativeScore,
                IncumbentConservativeScore = record.IncumbentConservativeScore,
                ConservativeLift = record.ConservativeLift,
                CandidateElo = record.CandidateElo,
                IncumbentElo = record.IncumbentElo,
                AvgCpuMsPerTick = record.AvgCpuMsPerTick,
                Metrics = CopyMetrics(record.Metrics),
                Reason = record.Reason
            };

            _cache.UpsertAsync(doc, new CultRecordHandle<ValhallaHypothesisDocument>(key)).GetAwaiter().GetResult();
            _cache.FlushAllBackingStores();
        }

        /// <inheritdoc />
        public IReadOnlyList<HypothesisRecord> ListHypotheses(string verseId)
        {
            ThrowIfDisposed();
            RequireId(verseId, nameof(verseId));

            var list = new List<HypothesisRecord>();
            foreach (ValhallaHypothesisDocument doc in _cache.GetAll<ValhallaHypothesisDocument>())
            {
                if (string.Equals(doc.VerseId, verseId, StringComparison.Ordinal))
                {
                    list.Add(FromDocument(doc));
                }
            }
            list.Sort(static (a, b) =>
            {
                int ts = string.CompareOrdinal(a.TimestampUtc, b.TimestampUtc);
                return ts != 0 ? ts : string.CompareOrdinal(a.HypothesisId, b.HypothesisId);
            });
            return list;
        }

        /// <inheritdoc />
        public void SaveRun(BenchmarkRunResult run)
        {
            ThrowIfDisposed();
            ThrowIfReadOnly();
            if (run == null) throw new ArgumentNullException(nameof(run));

            ValhallaRunDocument doc = ToDocument(run);
            CultRecordKey key = ValhallaRecordKeys.Run(run.Metadata.VerseId, run.Metadata.RunId);
            _cache.UpsertAsync(doc, new CultRecordHandle<ValhallaRunDocument>(key)).GetAwaiter().GetResult();
            _cache.FlushAllBackingStores();
        }

        /// <inheritdoc />
        public BenchmarkRunResult? GetRun(string verseId, string runId)
        {
            ThrowIfDisposed();
            RequireId(verseId, nameof(verseId));
            RequireId(runId, nameof(runId));

            CultRecordKey key = ValhallaRecordKeys.Run(verseId, runId);
            ValhallaRunDocument? doc = _cache.Get<ValhallaRunDocument>(key);
            if (doc == null || !string.Equals(doc.VerseId, verseId, StringComparison.Ordinal))
            {
                return null;
            }
            return FromDocument(doc);
        }

        /// <inheritdoc />
        public IReadOnlyList<BenchmarkRunMetadata> ListRuns(string verseId)
        {
            ThrowIfDisposed();
            RequireId(verseId, nameof(verseId));

            var list = new List<BenchmarkRunMetadata>();
            foreach (ValhallaRunDocument doc in _cache.GetAll<ValhallaRunDocument>())
            {
                if (string.Equals(doc.VerseId, verseId, StringComparison.Ordinal))
                {
                    list.Add(MetadataFromDocument(doc));
                }
            }
            list.Sort(static (a, b) =>
            {
                int ts = string.CompareOrdinal(a.TimestampUtc, b.TimestampUtc);
                return ts != 0 ? ts : string.CompareOrdinal(a.RunId, b.RunId);
            });
            return list;
        }

        /// <inheritdoc />
        public void SaveReplay(string verseId, string runId, int fixtureIndex, ValhallaReplayEnvelope envelope)
        {
            ThrowIfDisposed();
            ThrowIfReadOnly();
            RequireId(verseId, nameof(verseId));
            RequireId(runId, nameof(runId));
            if (fixtureIndex < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(fixtureIndex), "FixtureIndex must be >= 0.");
            }
            if (envelope == null) throw new ArgumentNullException(nameof(envelope));
            if (!string.Equals(envelope.VerseId, verseId, StringComparison.Ordinal))
            {
                throw new ArgumentException(
                    $"Replay envelope VerseId '{envelope.VerseId}' does not match store verseId '{verseId}'.",
                    nameof(envelope));
            }

            var doc = new ValhallaReplayDocument
            {
                VerseId = verseId,
                RunId = runId,
                FixtureIndex = fixtureIndex,
                EnvelopeBytes = envelope.ToBytes()
            };

            CultRecordKey key = ValhallaRecordKeys.Replay(verseId, runId, fixtureIndex);
            _cache.UpsertAsync(doc, new CultRecordHandle<ValhallaReplayDocument>(key)).GetAwaiter().GetResult();
            _cache.FlushAllBackingStores();
        }

        /// <inheritdoc />
        public ValhallaReplayEnvelope? GetReplay(string verseId, string runId, int fixtureIndex)
        {
            ThrowIfDisposed();
            RequireId(verseId, nameof(verseId));
            RequireId(runId, nameof(runId));
            if (fixtureIndex < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(fixtureIndex), "FixtureIndex must be >= 0.");
            }

            CultRecordKey key = ValhallaRecordKeys.Replay(verseId, runId, fixtureIndex);
            ValhallaReplayDocument? doc = _cache.Get<ValhallaReplayDocument>(key);
            if (doc == null ||
                !string.Equals(doc.VerseId, verseId, StringComparison.Ordinal) ||
                !string.Equals(doc.RunId, runId, StringComparison.Ordinal))
            {
                return null;
            }
            return ValhallaReplayEnvelope.Read(doc.EnvelopeBytes);
        }

        /// <inheritdoc />
        public IReadOnlyList<int> ListReplayFixtures(string verseId, string runId)
        {
            ThrowIfDisposed();
            RequireId(verseId, nameof(verseId));
            RequireId(runId, nameof(runId));

            var list = new List<int>();
            foreach (ValhallaReplayDocument doc in _cache.GetAll<ValhallaReplayDocument>())
            {
                if (string.Equals(doc.VerseId, verseId, StringComparison.Ordinal) &&
                    string.Equals(doc.RunId, runId, StringComparison.Ordinal))
                {
                    list.Add(doc.FixtureIndex);
                }
            }
            list.Sort();
            return list;
        }

        /// <inheritdoc />
        public void SaveSubmission(BenchmarkSubmissionReport report)
        {
            ThrowIfDisposed();
            ThrowIfReadOnly();
            if (report == null) throw new ArgumentNullException(nameof(report));

            var doc = new ValhallaSubmissionDocument
            {
                VerseId = report.VerseId,
                SubmissionId = report.SubmissionId,
                BotId = report.BotId,
                ArchitectureId = report.ArchitectureId,
                StrategyId = report.StrategyId,
                Track = (int)report.Track,
                SourceKind = (int)report.SourceKind,
                SourceSha256 = report.SourceSha256,
                Suite = (int)report.Suite,
                TimestampUtc = report.TimestampUtc,
                Elo = report.Elo,
                Uncertainty95 = report.Uncertainty95,
                Mu = report.Mu,
                Sigma = report.Sigma,
                ConservativeScore = report.ConservativeScore,
                Rank = report.Rank,
                TotalCompetitors = report.TotalCompetitors,
                WinPct = report.WinPct,
                AvgPlace = report.AvgPlace,
                AvgCpuMsPerTick = report.AvgCpuMsPerTick,
                MaxTickMs = report.MaxTickMs,
                Disqualified = report.Disqualified,
                Status = report.Status,
                Metrics = CopyMetrics(report.Metrics),
                AnchorBots = CopyStringArray(report.AnchorBots)
            };

            CultRecordKey key = ValhallaRecordKeys.Submission(report.VerseId, report.SubmissionId);
            _cache.UpsertAsync(doc, new CultRecordHandle<ValhallaSubmissionDocument>(key)).GetAwaiter().GetResult();
            _cache.FlushAllBackingStores();
        }

        /// <inheritdoc />
        public BenchmarkSubmissionReport? GetSubmission(string verseId, string submissionId)
        {
            ThrowIfDisposed();
            RequireId(verseId, nameof(verseId));
            RequireId(submissionId, nameof(submissionId));

            CultRecordKey key = ValhallaRecordKeys.Submission(verseId, submissionId);
            ValhallaSubmissionDocument? doc = _cache.Get<ValhallaSubmissionDocument>(key);
            if (doc == null || !string.Equals(doc.VerseId, verseId, StringComparison.Ordinal))
            {
                return null;
            }
            return FromDocument(doc);
        }

        /// <inheritdoc />
        public IReadOnlyList<BenchmarkSubmissionReport> ListSubmissions(string verseId)
        {
            ThrowIfDisposed();
            RequireId(verseId, nameof(verseId));

            var list = new List<BenchmarkSubmissionReport>();
            foreach (ValhallaSubmissionDocument doc in _cache.GetAll<ValhallaSubmissionDocument>())
            {
                if (string.Equals(doc.VerseId, verseId, StringComparison.Ordinal))
                {
                    list.Add(FromDocument(doc));
                }
            }
            list.Sort(static (a, b) =>
            {
                int ts = string.CompareOrdinal(a.TimestampUtc, b.TimestampUtc);
                return ts != 0 ? ts : string.CompareOrdinal(a.SubmissionId, b.SubmissionId);
            });
            return list;
        }

        /// <inheritdoc />
        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _cache.Dispose();
        }

        private void ThrowIfDisposed()
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(CultCacheValhallaStore));
            }
        }

        private void ThrowIfReadOnly()
        {
            if (_readOnly)
            {
                throw new InvalidOperationException("CultCacheValhallaStore is open in read-only mode.");
            }
        }

        private static void RequireId(string value, string paramName)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                throw new ArgumentException($"{paramName} cannot be null or whitespace.", paramName);
            }
        }

        private static Dictionary<string, double> CopyMetrics(IReadOnlyDictionary<string, double>? metrics)
        {
            if (metrics == null || metrics.Count == 0)
            {
                return new Dictionary<string, double>(0);
            }
            var copy = new Dictionary<string, double>(metrics.Count, StringComparer.Ordinal);
            foreach (KeyValuePair<string, double> pair in metrics)
            {
                copy[pair.Key] = pair.Value;
            }
            return copy;
        }

        private static string[] CopyStringArray(IReadOnlyList<string>? items)
        {
            if (items == null || items.Count == 0)
            {
                return Array.Empty<string>();
            }
            var arr = new string[items.Count];
            for (int i = 0; i < items.Count; i++)
            {
                arr[i] = items[i];
            }
            return arr;
        }

        private static ValhallaChampionDocument ToDocument(ChampionSlot slot)
        {
            var history = new ValhallaChampionHistoryDto[slot.History.Count];
            for (int i = 0; i < slot.History.Count; i++)
            {
                ChampionHistoryEntry h = slot.History[i];
                history[i] = new ValhallaChampionHistoryDto
                {
                    BotId = h.BotId,
                    ArchitectureId = h.ArchitectureId,
                    StrategyId = h.StrategyId,
                    SourceKind = (int)h.SourceKind,
                    SourceSha256 = h.SourceSha256,
                    SourcePayload = h.SourcePayload,
                    PromotedUtc = h.PromotedUtc,
                    ReplacedUtc = h.ReplacedUtc,
                    EvalRunId = h.EvalRunId,
                    ConservativeScore = h.ConservativeScore,
                    Elo = h.Elo,
                    Mu = h.Mu,
                    Sigma = h.Sigma
                };
            }

            return new ValhallaChampionDocument
            {
                VerseId = slot.VerseId,
                SlotKey = slot.SlotKey,
                ArchitectureId = slot.ArchitectureId,
                StrategyId = slot.StrategyId,
                BotId = slot.BotId,
                SourceKind = (int)slot.SourceKind,
                SourceSha256 = slot.SourceSha256,
                SourcePayload = slot.SourcePayload,
                PromotedUtc = slot.PromotedUtc,
                EvalRunId = slot.EvalRunId,
                ConservativeScore = slot.ConservativeScore,
                Elo = slot.Elo,
                Mu = slot.Mu,
                Sigma = slot.Sigma,
                History = history
            };
        }

        private static ChampionSlot FromDocument(ValhallaChampionDocument doc)
        {
            var history = new ChampionHistoryEntry[doc.History.Length];
            for (int i = 0; i < doc.History.Length; i++)
            {
                ValhallaChampionHistoryDto h = doc.History[i];
                history[i] = new ChampionHistoryEntry(
                    h.BotId,
                    h.ArchitectureId,
                    h.StrategyId,
                    (SubmissionKind)h.SourceKind,
                    h.SourceSha256,
                    h.SourcePayload,
                    h.PromotedUtc,
                    h.ReplacedUtc,
                    h.EvalRunId,
                    h.ConservativeScore,
                    h.Elo,
                    h.Mu,
                    h.Sigma);
            }

            return new ChampionSlot(
                doc.VerseId,
                doc.SlotKey,
                doc.ArchitectureId,
                doc.StrategyId,
                doc.BotId,
                (SubmissionKind)doc.SourceKind,
                doc.SourceSha256,
                doc.SourcePayload,
                doc.PromotedUtc,
                doc.EvalRunId,
                doc.ConservativeScore,
                doc.Elo,
                doc.Mu,
                doc.Sigma,
                history);
        }

        private static BotCandidateSpec FromDocument(ValhallaCandidateDocument doc)
        {
            return new BotCandidateSpec(
                doc.VerseId,
                doc.BotId,
                doc.ArchitectureId,
                doc.StrategyId,
                (SubmissionKind)doc.SourceKind,
                doc.SourceSha256,
                doc.SourcePayload,
                doc.ParentChampionId,
                doc.Hypothesis,
                doc.AuthorAgent,
                doc.CreatedUtc);
        }

        private static HypothesisRecord FromDocument(ValhallaHypothesisDocument doc)
        {
            return new HypothesisRecord(
                doc.VerseId,
                doc.HypothesisId,
                doc.TimestampUtc,
                doc.AuthorAgent,
                doc.SlotKey,
                doc.CandidateBotId,
                doc.ParentChampionId,
                doc.Hypothesis,
                doc.Status,
                doc.DevRunId,
                doc.EvalRunId,
                doc.CandidateConservativeScore,
                doc.IncumbentConservativeScore,
                doc.ConservativeLift,
                doc.CandidateElo,
                doc.IncumbentElo,
                doc.AvgCpuMsPerTick,
                doc.Metrics,
                doc.Reason);
        }

        private static ValhallaRunDocument ToDocument(BenchmarkRunResult run)
        {
            BenchmarkRunMetadata m = run.Metadata;

            var leaderboard = new ValhallaLeaderboardEntryDto[run.Leaderboard.Count];
            for (int i = 0; i < run.Leaderboard.Count; i++)
            {
                LeaderboardEntry e = run.Leaderboard[i];
                leaderboard[i] = new ValhallaLeaderboardEntryDto
                {
                    Rank = e.Rank,
                    BotId = e.BotId,
                    ArchitectureId = e.ArchitectureId,
                    StrategyId = e.StrategyId,
                    Elo = e.Elo,
                    Uncertainty95 = e.Uncertainty95,
                    Mu = e.Mu,
                    Sigma = e.Sigma,
                    ConservativeScore = e.ConservativeScore,
                    Matches = e.Matches,
                    SlotAppearances = e.SlotAppearances,
                    WinPct = e.WinPct,
                    AvgPlace = e.AvgPlace,
                    AvgCpuMsPerTick = e.AvgCpuMsPerTick,
                    MaxTickMs = e.MaxTickMs,
                    WorstSeed = e.WorstSeed,
                    Status = e.Status,
                    Disqualified = e.Disqualified,
                    Metrics = CopyMetrics(e.Metrics)
                };
            }

            var fixtures = new ValhallaFixtureResultDto[run.Fixtures.Count];
            for (int i = 0; i < run.Fixtures.Count; i++)
            {
                MatchFixtureResult fx = run.Fixtures[i];
                var slots = new ValhallaSlotMatchResultDto[fx.SlotResults.Count];
                for (int s = 0; s < fx.SlotResults.Count; s++)
                {
                    SlotMatchResult sr = fx.SlotResults[s];
                    slots[s] = new ValhallaSlotMatchResultDto
                    {
                        SlotId = sr.SlotId,
                        BotId = sr.BotId,
                        Rank = sr.Rank,
                        Disqualified = sr.Disqualified,
                        Faulted = sr.Faulted,
                        FaultMessage = sr.FaultMessage,
                        DecisionStopwatchTicks = sr.DecisionStopwatchTicks,
                        DecisionCalls = sr.DecisionCalls,
                        MaxDecisionMs = sr.MaxDecisionMs,
                        Metrics = CopyMetrics(sr.Metrics)
                    };
                }

                fixtures[i] = new ValhallaFixtureResultDto
                {
                    FixtureIndex = fx.Fixture.FixtureIndex,
                    ScenarioId = fx.Fixture.ScenarioId,
                    Seed = fx.Fixture.Seed,
                    SquadSize = fx.Fixture.SquadSize,
                    VariantTag = fx.Fixture.VariantTag,
                    SlotBotIds = CopyStringArray(fx.Fixture.SlotBotIds),
                    SquadBotIds = CopyStringArray(fx.Fixture.SquadBotIds),
                    EndReason = (int)fx.EndReason,
                    SimTime = fx.SimTime,
                    TickCount = fx.TickCount,
                    FinalDigest = fx.FinalDigest,
                    FaultMessage = fx.FaultMessage,
                    SlotResults = slots
                };
            }

            var telemetry = new ValhallaMatchSlotTelemetryDto[run.MatchTelemetryRows.Count];
            for (int i = 0; i < run.MatchTelemetryRows.Count; i++)
            {
                MatchSlotTelemetryRow r = run.MatchTelemetryRows[i];
                telemetry[i] = new ValhallaMatchSlotTelemetryDto
                {
                    FixtureIndex = r.FixtureIndex,
                    ScenarioId = r.ScenarioId,
                    Seed = r.Seed,
                    SquadSize = r.SquadSize,
                    VariantTag = r.VariantTag,
                    SlotId = r.SlotId,
                    BotId = r.BotId,
                    ArchitectureId = r.ArchitectureId,
                    StrategyId = r.StrategyId,
                    Rank = r.Rank,
                    Disqualified = r.Disqualified,
                    Faulted = r.Faulted,
                    DecisionCalls = r.DecisionCalls,
                    AvgCpuMsPerTick = r.AvgCpuMsPerTick,
                    MaxDecisionMs = r.MaxDecisionMs,
                    PreMu = r.PreMu,
                    PreSigma = r.PreSigma,
                    PostMu = r.PostMu,
                    PostSigma = r.PostSigma,
                    Metrics = CopyMetrics(r.Metrics)
                };
            }

            return new ValhallaRunDocument
            {
                VerseId = m.VerseId,
                RunId = m.RunId,
                VerseRev = m.VerseRev,
                CodeRev = m.CodeRev,
                CatalogRev = m.CatalogRev,
                HostClass = m.HostClass,
                Suite = (int)m.Suite,
                Mode = m.Mode,
                ScenarioFilter = m.ScenarioFilter,
                Mirrors = m.Mirrors,
                MaxSimSeconds = m.MaxSimSeconds,
                Threads = m.Threads,
                ElapsedSec = m.ElapsedSec,
                MatchesPerSec = m.MatchesPerSec,
                CpuBudgetMs = m.CpuBudgetMs,
                StrictCpu = m.StrictCpu,
                TimestampUtc = m.TimestampUtc,
                Warnings = CopyStringArray(run.Warnings),
                Leaderboard = leaderboard,
                Fixtures = fixtures,
                TelemetryRows = telemetry
            };
        }

        private static BenchmarkRunMetadata MetadataFromDocument(ValhallaRunDocument doc)
        {
            return new BenchmarkRunMetadata(
                doc.RunId,
                doc.VerseId,
                doc.VerseRev,
                doc.CodeRev,
                doc.CatalogRev,
                doc.HostClass,
                (BenchmarkSuite)doc.Suite,
                doc.Mode,
                doc.ScenarioFilter,
                doc.Mirrors,
                doc.MaxSimSeconds,
                doc.Threads,
                doc.ElapsedSec,
                doc.MatchesPerSec,
                doc.CpuBudgetMs,
                doc.StrictCpu,
                doc.TimestampUtc);
        }

        private static BenchmarkRunResult FromDocument(ValhallaRunDocument doc)
        {
            BenchmarkRunMetadata metadata = MetadataFromDocument(doc);

            var leaderboard = new LeaderboardEntry[doc.Leaderboard.Length];
            for (int i = 0; i < doc.Leaderboard.Length; i++)
            {
                ValhallaLeaderboardEntryDto e = doc.Leaderboard[i];
                leaderboard[i] = new LeaderboardEntry(
                    e.Rank,
                    e.BotId,
                    e.ArchitectureId,
                    e.StrategyId,
                    e.Elo,
                    e.Uncertainty95,
                    e.Mu,
                    e.Sigma,
                    e.ConservativeScore,
                    e.Matches,
                    e.SlotAppearances,
                    e.WinPct,
                    e.AvgPlace,
                    e.AvgCpuMsPerTick,
                    e.MaxTickMs,
                    e.WorstSeed,
                    e.Status,
                    e.Disqualified,
                    e.Metrics);
            }

            var fixtures = new MatchFixtureResult[doc.Fixtures.Length];
            for (int i = 0; i < doc.Fixtures.Length; i++)
            {
                ValhallaFixtureResultDto fx = doc.Fixtures[i];
                var slots = new SlotMatchResult[fx.SlotResults.Length];
                for (int s = 0; s < fx.SlotResults.Length; s++)
                {
                    ValhallaSlotMatchResultDto sr = fx.SlotResults[s];
                    slots[s] = new SlotMatchResult(
                        sr.SlotId,
                        sr.BotId,
                        sr.Rank,
                        sr.Disqualified,
                        sr.Faulted,
                        sr.FaultMessage,
                        sr.DecisionStopwatchTicks,
                        sr.DecisionCalls,
                        sr.MaxDecisionMs,
                        sr.Metrics);
                }

                var fixture = new MatchFixture(
                    fx.FixtureIndex,
                    fx.ScenarioId,
                    fx.Seed,
                    fx.SquadSize,
                    fx.VariantTag,
                    fx.SlotBotIds,
                    fx.SquadBotIds);

                fixtures[i] = new MatchFixtureResult(
                    fixture,
                    (MatchEndReason)fx.EndReason,
                    fx.SimTime,
                    fx.TickCount,
                    fx.FinalDigest,
                    fx.FaultMessage,
                    slots,
                    replay: null);
            }

            var telemetry = new MatchSlotTelemetryRow[doc.TelemetryRows.Length];
            for (int i = 0; i < doc.TelemetryRows.Length; i++)
            {
                ValhallaMatchSlotTelemetryDto r = doc.TelemetryRows[i];
                telemetry[i] = new MatchSlotTelemetryRow(
                    doc.VerseId,
                    doc.RunId,
                    r.FixtureIndex,
                    r.ScenarioId,
                    r.Seed,
                    r.SquadSize,
                    r.VariantTag,
                    r.SlotId,
                    r.BotId,
                    r.ArchitectureId,
                    r.StrategyId,
                    r.Rank,
                    r.Disqualified,
                    r.Faulted,
                    r.DecisionCalls,
                    r.AvgCpuMsPerTick,
                    r.MaxDecisionMs,
                    r.PreMu,
                    r.PreSigma,
                    r.PostMu,
                    r.PostSigma,
                    r.Metrics);
            }

            return new BenchmarkRunResult(
                metadata,
                leaderboard,
                fixtures,
                doc.Warnings,
                telemetry);
        }

        private static BenchmarkSubmissionReport FromDocument(ValhallaSubmissionDocument doc)
        {
            return new BenchmarkSubmissionReport(
                doc.SubmissionId,
                doc.VerseId,
                doc.BotId,
                doc.ArchitectureId,
                doc.StrategyId,
                (BenchmarkTrack)doc.Track,
                (SubmissionKind)doc.SourceKind,
                doc.SourceSha256,
                (BenchmarkSuite)doc.Suite,
                doc.TimestampUtc,
                doc.Elo,
                doc.Uncertainty95,
                doc.Mu,
                doc.Sigma,
                doc.ConservativeScore,
                doc.Rank,
                doc.TotalCompetitors,
                doc.WinPct,
                doc.AvgPlace,
                doc.AvgCpuMsPerTick,
                doc.MaxTickMs,
                doc.Disqualified,
                doc.Status,
                doc.Metrics,
                doc.AnchorBots);
        }
    }
}
