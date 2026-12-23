using System;
using System.Collections.Generic;
using System.Globalization;

namespace GameCult.Valhalla
{
    /// <summary>
    /// Stateless promotion gate deciding whether a candidate clears held-out evaluation to replace an incumbent champion.
    /// </summary>
    public static class PromotionGate
    {
        /// <summary>Default minimum conservative score (<c>mu - 3*sigma</c>) lift required for promotion.</summary>
        public const double DefaultMinConservativeLift = 0.5;

        /// <summary>Default minimum held-out evaluation match count required for promotion.</summary>
        public const int DefaultMinEvalMatches = 16;

        /// <summary>Default minimum per-scenario completion rate required for promotion.</summary>
        public const double DefaultMinCompletionRate = 0.95;

        /// <summary>
        /// Evaluates <paramref name="candidate"/> against <paramref name="incumbent"/> using <paramref name="evalRun"/>.
        /// </summary>
        public static PromotionVerdict Evaluate(
            BotCandidateSpec candidate,
            ChampionSlot incumbent,
            BenchmarkRunResult evalRun,
            BenchmarkSuite suite,
            bool strictCpu,
            double minLift = DefaultMinConservativeLift,
            int minMatches = DefaultMinEvalMatches,
            IReadOnlyList<string>? requiredScenarioIds = null,
            double minCompletionRate = DefaultMinCompletionRate)
        {
            if (candidate == null) throw new ArgumentNullException(nameof(candidate));
            if (incumbent == null) throw new ArgumentNullException(nameof(incumbent));
            if (evalRun == null) throw new ArgumentNullException(nameof(evalRun));

            if (!double.IsFinite(minLift) || minLift < 0.0)
            {
                throw new ArgumentOutOfRangeException(nameof(minLift), "MinLift must be finite and >= 0.");
            }
            if (minMatches < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(minMatches), "MinMatches must be >= 1.");
            }
            if (!double.IsFinite(minCompletionRate) || minCompletionRate <= 0.0 || minCompletionRate > 1.0)
            {
                throw new ArgumentOutOfRangeException(nameof(minCompletionRate), "MinCompletionRate must be finite in (0, 1].");
            }

            LeaderboardEntry? candEntry = FindEntry(evalRun.Leaderboard, candidate.BotId);
            LeaderboardEntry? incEntry = FindEntry(evalRun.Leaderboard, incumbent.BotId);

            double candCons = candEntry != null ? candEntry.ConservativeScore : double.NegativeInfinity;
            double incCons = incEntry != null ? incEntry.ConservativeScore : incumbent.ConservativeScore;
            double lift = double.IsFinite(candCons) && double.IsFinite(incCons)
                ? candCons - incCons
                : double.NegativeInfinity;
            double candElo = candEntry != null ? candEntry.Elo : 0.0;
            double incElo = incEntry != null ? incEntry.Elo : incumbent.Elo;
            int candMatches = candEntry != null ? candEntry.Matches : 0;
            bool candDq = candEntry == null || candEntry.Disqualified;

            if (!string.Equals(candidate.VerseId, incumbent.VerseId, StringComparison.Ordinal) ||
                !string.Equals(candidate.VerseId, evalRun.Metadata.VerseId, StringComparison.Ordinal))
            {
                return Verdict(
                    candidate, incumbent, suite, strictCpu, minLift,
                    candCons, incCons, lift, candElo, incElo, candMatches, candDq, promoted: false,
                    $"VerseId mismatch: candidate='{candidate.VerseId}', incumbent='{incumbent.VerseId}', run='{evalRun.Metadata.VerseId}'.");
            }

            if (!string.Equals(candidate.SlotKey, incumbent.SlotKey, StringComparison.Ordinal))
            {
                return Verdict(
                    candidate, incumbent, suite, strictCpu, minLift,
                    candCons, incCons, lift, candElo, incElo, candMatches, candDq, promoted: false,
                    $"SlotKey mismatch: candidate '{candidate.SlotKey}' cannot challenge incumbent slot '{incumbent.SlotKey}'.");
            }

            if (suite != BenchmarkSuite.Eval || evalRun.Metadata.Suite != BenchmarkSuite.Eval)
            {
                return Verdict(
                    candidate, incumbent, suite, strictCpu, minLift,
                    candCons, incCons, lift, candElo, incElo, candMatches, candDq, promoted: false,
                    $"Promotion gate requires held-out Eval suite; received arg='{suite}', run.Metadata.Suite='{evalRun.Metadata.Suite}'.");
            }

            if (!strictCpu || !evalRun.Metadata.StrictCpu)
            {
                return Verdict(
                    candidate, incumbent, suite, strictCpu && evalRun.Metadata.StrictCpu, minLift,
                    candCons, incCons, lift, candElo, incElo, candMatches, candDq, promoted: false,
                    $"Promotion gate requires StrictCpu=true on both gate and run metadata (arg={strictCpu}, run.Metadata.StrictCpu={evalRun.Metadata.StrictCpu}).");
            }

            if (candEntry == null)
            {
                return Verdict(
                    candidate, incumbent, suite, strictCpu, minLift,
                    0.0, incCons, double.NegativeInfinity, 0.0, incElo, 0, disqualified: true, promoted: false,
                    $"Candidate '{candidate.BotId}' not present in Eval leaderboard.");
            }

            if (incEntry == null)
            {
                return Verdict(
                    candidate, incumbent, suite, strictCpu, minLift,
                    candCons, incCons, double.NegativeInfinity, candElo, incElo, candMatches, candDq, promoted: false,
                    $"Incumbent '{incumbent.BotId}' not present in Eval leaderboard for head-to-head comparison.");
            }

            if (candEntry.Disqualified)
            {
                return Verdict(
                    candidate, incumbent, suite, strictCpu, minLift,
                    candCons, incCons, lift, candElo, incElo, candMatches, disqualified: true, promoted: false,
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "Candidate '{0}' disqualified ({1}, {2:F4} ms/tick).",
                        candidate.BotId, candEntry.Status, candEntry.AvgCpuMsPerTick));
            }

            if (candEntry.Matches < minMatches)
            {
                return Verdict(
                    candidate, incumbent, suite, strictCpu, minLift,
                    candCons, incCons, lift, candElo, incElo, candMatches, disqualified: false, promoted: false,
                    $"Insufficient Eval matches for '{candidate.BotId}': {candEntry.Matches} < required {minMatches}.");
            }

            if (evalRun.Fixtures.Count == 0)
            {
                return Verdict(
                    candidate, incumbent, suite, strictCpu, minLift,
                    candCons, incCons, lift, candElo, incElo, candMatches, disqualified: false, promoted: false,
                    "Evaluation run contains zero fixtures.");
            }

            IReadOnlyList<string> completionFailures = CheckScenarioCompletion(
                evalRun.Fixtures,
                requiredScenarioIds,
                minCompletionRate);

            if (completionFailures.Count > 0)
            {
                return Verdict(
                    candidate, incumbent, suite, strictCpu, minLift,
                    candCons, incCons, lift, candElo, incElo, candMatches, disqualified: false, promoted: false,
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "Insufficient match completion (< {0:P0}): {1}.",
                        minCompletionRate,
                        string.Join(", ", completionFailures)));
            }

            if (!double.IsFinite(lift) || lift < minLift)
            {
                return Verdict(
                    candidate, incumbent, suite, strictCpu, minLift,
                    candCons, incCons, lift, candElo, incElo, candMatches, disqualified: false, promoted: false,
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "Conservative score lift {0:F3} < required minLift {1:F3} (cand={2:F3}, inc={3:F3}).",
                        lift, minLift, candCons, incCons));
            }

            return Verdict(
                candidate, incumbent, suite, strictCpu, minLift,
                candCons, incCons, lift, candElo, incElo, candMatches, disqualified: false, promoted: true,
                string.Format(
                    CultureInfo.InvariantCulture,
                    "PROMOTED on Eval: cand(u-3s)={0:F3} >= inc(u-3s)={1:F3} + {2:F3} (lift=+{3:F3}, Elo={4:F1} vs {5:F1}).",
                    candCons, incCons, minLift, lift, candElo, incElo));
        }

        /// <summary>
        /// Verifies that every required scenario and every observed scenario in <paramref name="fixtures"/>
        /// achieves at least <paramref name="minCompletionRate"/> with <see cref="MatchEndReason.Completed"/>.
        /// </summary>
        public static IReadOnlyList<string> CheckScenarioCompletion(
            IReadOnlyList<MatchFixtureResult> fixtures,
            IReadOnlyList<string>? requiredScenarioIds = null,
            double minCompletionRate = DefaultMinCompletionRate)
        {
            if (fixtures == null) throw new ArgumentNullException(nameof(fixtures));
            if (!double.IsFinite(minCompletionRate) || minCompletionRate <= 0.0 || minCompletionRate > 1.0)
            {
                throw new ArgumentOutOfRangeException(nameof(minCompletionRate), "MinCompletionRate must be finite in (0, 1].");
            }

            if (fixtures.Count == 0)
            {
                return new[] { "no fixtures executed" };
            }

            var totals = new Dictionary<string, int>(StringComparer.Ordinal);
            var completed = new Dictionary<string, int>(StringComparer.Ordinal);

            for (int i = 0; i < fixtures.Count; i++)
            {
                MatchFixtureResult fx = fixtures[i];
                string sid = fx.Fixture.ScenarioId;
                totals.TryGetValue(sid, out int t);
                totals[sid] = t + 1;
                if (fx.EndReason == MatchEndReason.Completed)
                {
                    completed.TryGetValue(sid, out int c);
                    completed[sid] = c + 1;
                }
            }

            var failures = new List<string>();
            var checkedIds = new HashSet<string>(StringComparer.Ordinal);

            if (requiredScenarioIds != null)
            {
                for (int i = 0; i < requiredScenarioIds.Count; i++)
                {
                    string req = requiredScenarioIds[i];
                    if (string.IsNullOrWhiteSpace(req) || !checkedIds.Add(req))
                    {
                        continue;
                    }

                    totals.TryGetValue(req, out int total);
                    completed.TryGetValue(req, out int done);
                    double rate = total > 0 ? (double)done / total : 0.0;
                    if (total == 0 || rate < minCompletionRate)
                    {
                        failures.Add(string.Format(
                            CultureInfo.InvariantCulture,
                            "{0} {1}/{2} ({3:P1})",
                            req, done, total, rate));
                    }
                }
            }

            var observed = new List<string>(totals.Keys);
            observed.Sort(StringComparer.Ordinal);
            for (int i = 0; i < observed.Count; i++)
            {
                string sid = observed[i];
                if (!checkedIds.Add(sid))
                {
                    continue;
                }

                int total = totals[sid];
                completed.TryGetValue(sid, out int done);
                double rate = total > 0 ? (double)done / total : 0.0;
                if (rate < minCompletionRate)
                {
                    failures.Add(string.Format(
                        CultureInfo.InvariantCulture,
                        "{0} {1}/{2} ({3:P1})",
                        sid, done, total, rate));
                }
            }

            return failures;
        }

        private static PromotionVerdict Verdict(
            BotCandidateSpec candidate,
            ChampionSlot incumbent,
            BenchmarkSuite suite,
            bool strictCpu,
            double minLift,
            double candCons,
            double incCons,
            double lift,
            double candElo,
            double incElo,
            int candMatches,
            bool disqualified,
            bool promoted,
            string reason)
        {
            return new PromotionVerdict(
                verseId: candidate.VerseId,
                promoted: promoted,
                slotKey: candidate.SlotKey,
                candidateBotId: candidate.BotId,
                incumbentBotId: incumbent.BotId,
                suite: suite,
                strictCpu: strictCpu,
                minLift: minLift,
                candidateConservativeScore: candCons,
                incumbentConservativeScore: incCons,
                conservativeLift: lift,
                candidateElo: candElo,
                incumbentElo: incElo,
                candidateMatches: candMatches,
                disqualified: disqualified,
                reason: reason);
        }

        private static LeaderboardEntry? FindEntry(IReadOnlyList<LeaderboardEntry> entries, string botId)
        {
            for (int i = 0; i < entries.Count; i++)
            {
                if (string.Equals(entries[i].BotId, botId, StringComparison.Ordinal))
                {
                    return entries[i];
                }
            }
            return null;
        }
    }
}
