using System;
using System.Collections.Generic;

namespace GameCult.Valhalla
{
    /// <summary>
    /// Fail-closed promotion evaluator enforcing lineage, determinism, CPU budget, completion rate,
    /// role balance, fixture cross-checks, and statistical lift before champion replacement.
    /// </summary>
    public static class PromotionGate
    {
        /// <summary>
        /// Evaluates whether <paramref name="candidateBotId"/> in <paramref name="runResult"/> qualifies
        /// to replace <paramref name="incumbent"/> (or claim an unseeded lineage slot when null).
        /// </summary>
        public static PromotionVerdict Evaluate(
            BenchmarkRunResult runResult,
            string candidateBotId,
            ChampionSlot? incumbent = null,
            double minLift = 0.0,
            int minMatches = 1,
            double minCompletionRate = 0.8,
            int minMatchesPerRole = 1,
            IReadOnlyList<string>? requiredScenarioIds = null,
            bool allowBaselineBootstrap = false)
        {
            if (runResult == null) throw new ArgumentNullException(nameof(runResult));
            if (string.IsNullOrWhiteSpace(candidateBotId))
            {
                throw new ArgumentException("CandidateBotId cannot be null or whitespace.", nameof(candidateBotId));
            }
            if (!double.IsFinite(minLift))
            {
                throw new ArgumentOutOfRangeException(nameof(minLift), "MinLift must be finite.");
            }
            if (minMatches < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(minMatches), "MinMatches must be >= 1.");
            }
            if (!double.IsFinite(minCompletionRate) || minCompletionRate < 0.0 || minCompletionRate > 1.0)
            {
                throw new ArgumentOutOfRangeException(nameof(minCompletionRate), "MinCompletionRate must be in [0, 1].");
            }
            if (minMatchesPerRole < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(minMatchesPerRole), "MinMatchesPerRole must be >= 0.");
            }

            var reasons = new List<string>();
            BenchmarkRunMetadata meta = runResult.Metadata;

            if (meta.Track != BenchmarkTrack.Eval)
            {
                reasons.Add($"Track must be BenchmarkTrack.Eval (actual {meta.Track}).");
            }
            if (meta.CpuPolicy != CpuBudgetPolicy.ForfeitSide && meta.CpuPolicy != CpuBudgetPolicy.AbortMatch)
            {
                reasons.Add($"CpuPolicy must be ForfeitSide or AbortMatch for promotion (actual {meta.CpuPolicy}).");
            }
            if (!double.IsFinite(meta.CpuBudgetMs) || meta.CpuBudgetMs <= 0.0)
            {
                reasons.Add($"CpuBudgetMs must be finite and > 0 for promotion (actual {meta.CpuBudgetMs}).");
            }
            if (runResult.Fixtures.Count == 0)
            {
                reasons.Add("Run has zero fixtures.");
            }

            var seenBots = new HashSet<string>(StringComparer.Ordinal);
            var dupBots = new HashSet<string>(StringComparer.Ordinal);
            LeaderboardEntry? candEntry = null;
            LeaderboardEntry? incEntry = null;

            for (int i = 0; i < runResult.Leaderboard.Count; i++)
            {
                LeaderboardEntry entry = runResult.Leaderboard[i];
                if (!seenBots.Add(entry.BotId))
                {
                    dupBots.Add(entry.BotId);
                }
                if (string.Equals(entry.BotId, candidateBotId, StringComparison.Ordinal))
                {
                    candEntry = entry;
                }
                if (incumbent != null && string.Equals(entry.BotId, incumbent.BotId, StringComparison.Ordinal))
                {
                    incEntry = entry;
                }
            }

            if (dupBots.Count > 0)
            {
                reasons.Add("Leaderboard contains duplicate BotId entries.");
            }

            if (candEntry == null)
            {
                reasons.Add($"Candidate '{candidateBotId}' not found in Leaderboard.");
            }

            // Derive authoritative counts directly from Fixtures
            var derived = new Dictionary<string, DerivedBotStats>(StringComparer.Ordinal);
            var scenarioTotals = new Dictionary<string, int>(StringComparer.Ordinal);
            var scenarioCompleted = new Dictionary<string, int>(StringComparer.Ordinal);

            for (int i = 0; i < runResult.Fixtures.Count; i++)
            {
                MatchFixtureResult fx = runResult.Fixtures[i];
                string scen = fx.Fixture.ScenarioId;
                scenarioTotals.TryGetValue(scen, out int tot);
                scenarioTotals[scen] = tot + 1;
                if (fx.EndReason == MatchEndReason.Completed)
                {
                    scenarioCompleted.TryGetValue(scen, out int comp);
                    scenarioCompleted[scen] = comp + 1;
                }

                for (int s = 0; s < fx.SideResults.Count; s++)
                {
                    SideMatchResult sr = fx.SideResults[s];
                    if (!derived.TryGetValue(sr.BotId, out DerivedBotStats? d))
                    {
                        d = new DerivedBotStats();
                        derived[sr.BotId] = d;
                    }
                    d.Matches++;
                    if (sr.Disqualified) d.Disqualified++;
                    if (sr.Faulted) d.Faulted++;
                    d.DecisionCalls += sr.DecisionCalls;
                    d.RoleCounts.TryGetValue(sr.RoleId, out int rc);
                    d.RoleCounts[sr.RoleId] = rc + 1;

                    if (fx.EndReason == MatchEndReason.Completed && !sr.Disqualified && fx.TickCount > 0 && sr.DecisionCalls <= 0)
                    {
                        d.HasZeroDecisionCompletedFixture = true;
                    }
                }
            }

            if (candEntry != null)
            {
                ValidateEntryAgainstDerived(candEntry, "Candidate", derived, minMatches, reasons);
                ValidateSubmissionHash(candEntry, runResult.SubmissionHashesByBotId, "Candidate", reasons);

                if (!meta.Roster.IsSymmetric)
                {
                    for (int r = 0; r < meta.Roster.DistinctRoles.Count; r++)
                    {
                        string role = meta.Roster.DistinctRoles[r];
                        int roleCount = candEntry.RoleCounts.TryGetValue(role, out int c) ? c : 0;
                        if (roleCount < minMatchesPerRole)
                        {
                            reasons.Add($"Candidate role '{role}' match count {roleCount} < minMatchesPerRole {minMatchesPerRole}.");
                        }
                    }
                }
            }

            // Per-ScenarioId completion rate
            var scenariosToCheck = new List<string>();
            if (requiredScenarioIds != null && requiredScenarioIds.Count > 0)
            {
                for (int i = 0; i < requiredScenarioIds.Count; i++)
                {
                    if (!string.IsNullOrWhiteSpace(requiredScenarioIds[i]))
                    {
                        scenariosToCheck.Add(requiredScenarioIds[i]);
                    }
                }
            }
            if (scenariosToCheck.Count == 0)
            {
                foreach (string scen in scenarioTotals.Keys)
                {
                    scenariosToCheck.Add(scen);
                }
                scenariosToCheck.Sort(StringComparer.Ordinal);
            }

            for (int i = 0; i < scenariosToCheck.Count; i++)
            {
                string scen = scenariosToCheck[i];
                if (!scenarioTotals.TryGetValue(scen, out int total) || total <= 0)
                {
                    reasons.Add($"Required scenario '{scen}' has 0 fixtures.");
                    continue;
                }
                scenarioCompleted.TryGetValue(scen, out int comp);
                double rate = comp / (double)total;
                if (rate + 1e-12 < minCompletionRate)
                {
                    reasons.Add($"Scenario '{scen}' completion rate {rate:F3} < {minCompletionRate:F3}.");
                }
            }

            double conservativeLift = candEntry != null ? candEntry.ConservativeScore : double.NaN;
            if (candEntry != null && !double.IsFinite(candEntry.ConservativeScore))
            {
                reasons.Add("Candidate ConservativeScore is not finite.");
            }

            if (incumbent != null)
            {
                if (!string.Equals(meta.VerseId, incumbent.VerseId, StringComparison.Ordinal))
                {
                    reasons.Add($"VerseId mismatch: run '{meta.VerseId}' != incumbent '{incumbent.VerseId}'.");
                }
                if (!string.Equals(meta.LeagueId, incumbent.LeagueId, StringComparison.Ordinal))
                {
                    reasons.Add($"LeagueId mismatch: run '{meta.LeagueId}' != incumbent '{incumbent.LeagueId}'.");
                }
                if (!meta.HostClass.Equals(incumbent.HostClass))
                {
                    reasons.Add($"HostClass mismatch: run '{meta.HostClass}' != incumbent '{incumbent.HostClass}'.");
                }
                if (string.Equals(candidateBotId, incumbent.BotId, StringComparison.Ordinal))
                {
                    reasons.Add($"CandidateBotId '{candidateBotId}' equals incumbent BotId.");
                }

                if (candEntry != null &&
                    (!string.Equals(candEntry.ArchitectureId, incumbent.ArchitectureId, StringComparison.Ordinal) ||
                     !string.Equals(candEntry.StrategyId, incumbent.StrategyId, StringComparison.Ordinal)))
                {
                    reasons.Add($"Candidate lineage ({candEntry.ArchitectureId}, {candEntry.StrategyId}) != incumbent ({incumbent.ArchitectureId}, {incumbent.StrategyId}).");
                }

                bool isUnratedSeed = incumbent.History.Count == 0 && string.IsNullOrEmpty(incumbent.EvalRunId);
                if (!(allowBaselineBootstrap && isUnratedSeed))
                {
                    if (meta.VerseRev != incumbent.VerseRev)
                    {
                        reasons.Add($"VerseRev mismatch: run {meta.VerseRev} != incumbent {incumbent.VerseRev}.");
                    }
                    if (!string.Equals(meta.CodeRev, incumbent.CodeRev, StringComparison.Ordinal))
                    {
                        reasons.Add($"CodeRev mismatch: run '{meta.CodeRev}' != incumbent '{incumbent.CodeRev}'.");
                    }
                    if (!string.Equals(meta.CatalogRev, incumbent.CatalogRev, StringComparison.Ordinal))
                    {
                        reasons.Add($"CatalogRev mismatch: run '{meta.CatalogRev}' != incumbent '{incumbent.CatalogRev}'.");
                    }
                    if (!string.Equals(meta.OntologyDigest, incumbent.OntologyDigest, StringComparison.Ordinal))
                    {
                        reasons.Add($"OntologyDigest mismatch: run '{meta.OntologyDigest}' != incumbent '{incumbent.OntologyDigest}'.");
                    }
                }

                if (incEntry == null)
                {
                    reasons.Add($"Incumbent '{incumbent.BotId}' not found in Leaderboard.");
                }
                else
                {
                    ValidateEntryAgainstDerived(incEntry, "Incumbent", derived, minMatches, reasons);
                    ValidateSubmissionHash(incEntry, runResult.SubmissionHashesByBotId, "Incumbent", reasons);
                    if (!string.Equals(incEntry.SourceSha256, incumbent.SourceSha256, StringComparison.Ordinal))
                    {
                        reasons.Add($"Incumbent Leaderboard SourceSha256 '{incEntry.SourceSha256}' != ChampionSlot SourceSha256 '{incumbent.SourceSha256}'.");
                    }

                    if (candEntry != null)
                    {
                        conservativeLift = candEntry.ConservativeScore - incEntry.ConservativeScore;
                        if (!double.IsFinite(conservativeLift))
                        {
                            reasons.Add("ConservativeLift is not finite.");
                        }
                        else if (conservativeLift < minLift)
                        {
                            reasons.Add($"ConservativeLift {conservativeLift:F4} < minLift {minLift:F4}.");
                        }
                    }
                }
            }

            return new PromotionVerdict(
                accepted: reasons.Count == 0,
                reasons: reasons,
                conservativeLift: conservativeLift,
                candidateEntry: candEntry,
                incumbentEntry: incEntry,
                candidateBotId: candidateBotId,
                incumbentBotId: incumbent?.BotId);
        }

        private static void ValidateEntryAgainstDerived(
            LeaderboardEntry entry,
            string label,
            IReadOnlyDictionary<string, DerivedBotStats> derivedByBot,
            int minMatches,
            List<string> reasons)
        {
            if (entry.Status != CompetitorStatus.Ok)
            {
                reasons.Add($"{label} '{entry.BotId}' status is {entry.Status} (expected Ok).");
            }
            if (entry.Matches < minMatches)
            {
                reasons.Add($"{label} '{entry.BotId}' Matches {entry.Matches} < minMatches {minMatches}.");
            }
            if (entry.Disqualified != 0)
            {
                reasons.Add($"{label} '{entry.BotId}' Disqualified={entry.Disqualified} (must be 0).");
            }
            if (entry.Faulted != 0)
            {
                reasons.Add($"{label} '{entry.BotId}' Faulted={entry.Faulted} (must be 0).");
            }
            if (entry.DecisionCalls <= 0)
            {
                reasons.Add($"{label} '{entry.BotId}' DecisionCalls={entry.DecisionCalls} (must be > 0).");
            }
            if (!double.IsFinite(entry.Mu) || !double.IsFinite(entry.Sigma))
            {
                reasons.Add($"{label} '{entry.BotId}' Mu/Sigma must be finite (Mu={entry.Mu}, Sigma={entry.Sigma}).");
            }

            if (!derivedByBot.TryGetValue(entry.BotId, out DerivedBotStats? derived))
            {
                reasons.Add($"{label} '{entry.BotId}' has zero fixture appearances.");
                return;
            }

            if (derived.Matches != entry.Matches ||
                derived.Disqualified != entry.Disqualified ||
                derived.Faulted != entry.Faulted ||
                derived.DecisionCalls != entry.DecisionCalls ||
                !RoleCountsEqual(derived.RoleCounts, entry.RoleCounts))
            {
                reasons.Add($"{label} '{entry.BotId}' Leaderboard counts do not match derived fixture telemetry.");
            }

            if (derived.HasZeroDecisionCompletedFixture)
            {
                reasons.Add($"{label} '{entry.BotId}' had 0 DecisionCalls in a completed non-forfeited fixture with TickCount > 0.");
            }
        }

        private static void ValidateSubmissionHash(
            LeaderboardEntry entry,
            IReadOnlyDictionary<string, string> hashesByBotId,
            string label,
            List<string> reasons)
        {
            if (!ValhallaReplayEnvelope.IsValidSha256Hex(entry.SourceSha256))
            {
                reasons.Add($"{label} '{entry.BotId}' has invalid SourceSha256.");
                return;
            }
            if (!hashesByBotId.TryGetValue(entry.BotId, out string? recordedHash) ||
                !string.Equals(recordedHash, entry.SourceSha256, StringComparison.Ordinal))
            {
                reasons.Add($"{label} '{entry.BotId}' SourceSha256 does not match SubmissionHashesByBotId.");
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

        private sealed class DerivedBotStats
        {
            public int Matches;
            public int Disqualified;
            public int Faulted;
            public long DecisionCalls;
            public bool HasZeroDecisionCompletedFixture;
            public readonly Dictionary<string, int> RoleCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        }
    }
}
