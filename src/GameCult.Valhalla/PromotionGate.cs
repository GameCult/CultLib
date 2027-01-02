using System;
using System.Collections.Generic;
using System.Diagnostics;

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
            bool allowBaselineBootstrap = false,
            int maxCpuWarmupCalls = 0,
            int maxCpuConsecutiveViolationsToForfeit = 1,
            OpenSkillConfig? expectedOpenSkillConfig = null)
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
            if (maxCpuWarmupCalls < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxCpuWarmupCalls), "MaxCpuWarmupCalls must be >= 0.");
            }
            if (maxCpuConsecutiveViolationsToForfeit < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(maxCpuConsecutiveViolationsToForfeit), "MaxCpuConsecutiveViolationsToForfeit must be >= 1.");
            }
            if (expectedOpenSkillConfig != null)
            {
                OpenSkillEngine.ValidateConfig(expectedOpenSkillConfig, nameof(expectedOpenSkillConfig));
            }

            var reasons = new List<string>();
            BenchmarkRunMetadata meta = runResult.Metadata;
            OpenSkillConfig expectedOs = expectedOpenSkillConfig ?? OpenSkillConfig.Default;
            OpenSkillConfig effectiveOs = meta.OpenSkillConfig ?? OpenSkillConfig.Default;
            if (!effectiveOs.Equals(expectedOs))
            {
                reasons.Add("Metadata.OpenSkillConfig does not match expectedOpenSkillConfig.");
            }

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
            if (meta.CpuWarmupCalls > maxCpuWarmupCalls)
            {
                reasons.Add($"CpuWarmupCalls {meta.CpuWarmupCalls} exceeds gate maximum {maxCpuWarmupCalls}.");
            }
            if (meta.CpuConsecutiveViolationsToForfeit > maxCpuConsecutiveViolationsToForfeit)
            {
                reasons.Add($"CpuConsecutiveViolationsToForfeit {meta.CpuConsecutiveViolationsToForfeit} exceeds gate maximum {maxCpuConsecutiveViolationsToForfeit}.");
            }
            if (runResult.Fixtures.Count == 0)
            {
                reasons.Add("Run has zero fixtures.");
            }
            if (meta.FixtureCount != runResult.Fixtures.Count)
            {
                reasons.Add($"Metadata FixtureCount {meta.FixtureCount} != Fixtures.Count {runResult.Fixtures.Count}.");
            }
            if (!string.IsNullOrEmpty(meta.OntologyDigest) && !ValhallaReplayEnvelope.IsValidSha256Hex(meta.OntologyDigest))
            {
                reasons.Add($"Metadata OntologyDigest '{meta.OntologyDigest}' is not a valid 64-character lowercase SHA-256 hex digest.");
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

            // Derive authoritative counts directly from Fixtures (per-bot scenario stats avoid dilution by unrelated bots)
            var derived = new Dictionary<string, DerivedBotStats>(StringComparer.Ordinal);
            var unionFind = new BotUnionFind();
            int hostFaultedFixtures = 0;
            bool fixtureIndicesValid = true;
            var seenFixtureIndices = new bool[runResult.Fixtures.Count];
            var orderedFixtures = new MatchFixtureResult[runResult.Fixtures.Count];

            for (int i = 0; i < runResult.Fixtures.Count; i++)
            {
                MatchFixtureResult fx = runResult.Fixtures[i];
                int fxIdx = fx.Fixture.FixtureIndex;
                if ((uint)fxIdx >= (uint)runResult.Fixtures.Count)
                {
                    fixtureIndicesValid = false;
                    reasons.Add($"FixtureIndex {fxIdx} is outside contiguous range [0, {runResult.Fixtures.Count - 1}].");
                }
                else if (seenFixtureIndices[fxIdx])
                {
                    fixtureIndicesValid = false;
                    reasons.Add($"Duplicate FixtureIndex {fxIdx} in Fixtures.");
                }
                else
                {
                    seenFixtureIndices[fxIdx] = true;
                    orderedFixtures[fxIdx] = fx;
                }

                if (fx.SideResults.Count != fx.Fixture.SideBotIds.Length ||
                    fx.SideResults.Count != meta.Roster.SideCount ||
                    fx.Fixture.Sides.Length != meta.Roster.SideCount)
                {
                    reasons.Add(
                        $"Fixture {fxIdx} side counts (SideResults={fx.SideResults.Count}, SideBotIds={fx.Fixture.SideBotIds.Length}, Sides={fx.Fixture.Sides.Length}) " +
                        $"do not match Metadata.Roster.SideCount ({meta.Roster.SideCount}).");
                }
                else
                {
                    for (int s = 0; s < fx.SideResults.Count; s++)
                    {
                        SideMatchResult srCheck = fx.SideResults[s];
                        if (srCheck.SideId != s)
                        {
                            reasons.Add($"Fixture {fxIdx} SideResults[{s}].SideId ({srCheck.SideId}) != {s}.");
                        }
                        if (!string.Equals(srCheck.BotId, fx.Fixture.SideBotIds[s], StringComparison.Ordinal))
                        {
                            reasons.Add($"Fixture {fxIdx} SideResults[{s}].BotId '{srCheck.BotId}' != Fixture.SideBotIds[{s}] '{fx.Fixture.SideBotIds[s]}'.");
                        }
                        if (!string.Equals(srCheck.RoleId, fx.Fixture.Sides[s].RoleId, StringComparison.Ordinal) ||
                            srCheck.UnitCount != fx.Fixture.Sides[s].UnitCount)
                        {
                            reasons.Add($"Fixture {fxIdx} SideResults[{s}] ({srCheck.RoleId}x{srCheck.UnitCount}) != Fixture.Sides[{s}] ({fx.Fixture.Sides[s].RoleId}x{fx.Fixture.Sides[s].UnitCount}).");
                        }
                        if (!string.Equals(srCheck.RoleId, meta.Roster.Sides[s].RoleId, StringComparison.Ordinal) ||
                            srCheck.UnitCount != meta.Roster.Sides[s].UnitCount)
                        {
                            reasons.Add($"Fixture {fxIdx} SideResults[{s}] ({srCheck.RoleId}x{srCheck.UnitCount}) != Metadata.Roster.Sides[{s}] ({meta.Roster.Sides[s].RoleId}x{meta.Roster.Sides[s].UnitCount}).");
                        }
                    }
                }

                string scen = fx.Fixture.ScenarioId;
                bool isCompleted = fx.EndReason == MatchEndReason.Completed;
                bool hasSideFault = HasAnySideFault(fx);
                bool isRated = IsRatedFixture(fx, hasSideFault);
                if (fx.EndReason == MatchEndReason.Faulted && !hasSideFault)
                {
                    hostFaultedFixtures++;
                }

                int minRank = int.MaxValue;
                int minRankCount = 0;
                if (isRated)
                {
                    for (int s = 0; s < fx.SideResults.Count; s++)
                    {
                        int r = fx.SideResults[s].Rank;
                        if (r < 1)
                        {
                            reasons.Add($"Rated fixture {fxIdx} SideResults[{s}].Rank {r} < 1.");
                        }
                        if (r < minRank)
                        {
                            minRank = r;
                            minRankCount = 1;
                        }
                        else if (r == minRank)
                        {
                            minRankCount++;
                        }
                    }
                }

                var seenInFixture = new HashSet<string>(StringComparer.Ordinal);
                string? firstBot = null;

                for (int s = 0; s < fx.SideResults.Count; s++)
                {
                    SideMatchResult sr = fx.SideResults[s];
                    if (!derived.TryGetValue(sr.BotId, out DerivedBotStats? d))
                    {
                        d = new DerivedBotStats();
                        derived[sr.BotId] = d;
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
                    if (sr.DecisionStopwatchTicks < 0 || sr.DecisionCalls < 0 ||
                        sr.PostWarmupDecisionStopwatchTicks < 0 || sr.PostWarmupDecisionCalls < 0 ||
                        sr.PostWarmupDecisionCalls > sr.DecisionCalls ||
                        sr.PostWarmupDecisionStopwatchTicks > sr.DecisionStopwatchTicks ||
                        (sr.PostWarmupDecisionCalls == 0 && sr.PostWarmupDecisionStopwatchTicks > 0) ||
                        !double.IsFinite(sr.MaxDecisionMs) || sr.MaxDecisionMs < 0.0)
                    {
                        reasons.Add($"Fixture {fxIdx} SideResults[{s}] has invalid negative, non-finite, or inconsistent CPU telemetry.");
                    }
                    else if (meta.CpuWarmupCalls == 0 &&
                             (sr.PostWarmupDecisionCalls != sr.DecisionCalls ||
                              sr.PostWarmupDecisionStopwatchTicks != sr.DecisionStopwatchTicks))
                    {
                        reasons.Add($"Fixture {fxIdx} SideResults[{s}] post-warmup telemetry ({sr.PostWarmupDecisionCalls}/{sr.PostWarmupDecisionStopwatchTicks}) does not match total telemetry ({sr.DecisionCalls}/{sr.DecisionStopwatchTicks}) when CpuWarmupCalls == 0.");
                    }
                    else if (meta.CpuWarmupCalls > 0 &&
                             sr.PostWarmupDecisionCalls != Math.Max(0L, sr.DecisionCalls - meta.CpuWarmupCalls))
                    {
                        reasons.Add($"Fixture {fxIdx} SideResults[{s}] PostWarmupDecisionCalls ({sr.PostWarmupDecisionCalls}) does not match DecisionCalls - CpuWarmupCalls ({Math.Max(0L, sr.DecisionCalls - meta.CpuWarmupCalls)}).");
                    }
                    else
                    {
                        if (meta.CpuBudgetMs > 0.0 &&
                            meta.CpuWarmupCalls == 0 &&
                            meta.CpuConsecutiveViolationsToForfeit == 1 &&
                            (isRated || isCompleted) &&
                            !sr.Disqualified &&
                            sr.MaxDecisionMs > meta.CpuBudgetMs + 1e-6)
                        {
                            reasons.Add($"Fixture {fxIdx} SideResults[{s}] MaxDecisionMs ({sr.MaxDecisionMs:F4} ms) exceeds CpuBudgetMs ({meta.CpuBudgetMs:F4} ms) with CpuWarmupCalls == 0 and CpuConsecutiveViolationsToForfeit == 1.");
                        }
                        try
                        {
                            checked
                            {
                                d.DecisionStopwatchTicks += sr.DecisionStopwatchTicks;
                                d.DecisionCalls += sr.DecisionCalls;
                                d.PostWarmupDecisionStopwatchTicks += sr.PostWarmupDecisionStopwatchTicks;
                                d.PostWarmupDecisionCalls += sr.PostWarmupDecisionCalls;
                            }
                        }
                        catch (OverflowException)
                        {
                            reasons.Add($"Fixture {fxIdx} SideResults[{s}] CPU telemetry caused 64-bit integer overflow.");
                        }
                        if (sr.MaxDecisionMs > d.MaxCpuMs)
                        {
                            d.MaxCpuMs = sr.MaxDecisionMs;
                        }
                    }
                    d.RoleCounts.TryGetValue(sr.RoleId, out int rc);
                    d.RoleCounts[sr.RoleId] = rc + 1;

                    if (seenInFixture.Add(sr.BotId))
                    {
                        d.ScenarioTotals.TryGetValue(scen, out int st);
                        d.ScenarioTotals[scen] = st + 1;
                        if (isCompleted)
                        {
                            d.ScenarioCompleted.TryGetValue(scen, out int sc);
                            d.ScenarioCompleted[scen] = sc + 1;
                        }
                    }

                    if ((fx.EndReason == MatchEndReason.Completed || fx.EndReason == MatchEndReason.Timeout) &&
                        (fx.TickCount <= 0 || (!sr.Disqualified && sr.DecisionCalls <= 0)))
                    {
                        d.HasZeroDecisionCompletedFixture = true;
                    }

                    if (isRated)
                    {
                        unionFind.Ensure(sr.BotId);
                        if (firstBot == null)
                        {
                            firstBot = sr.BotId;
                        }
                        else
                        {
                            unionFind.Union(firstBot, sr.BotId);
                        }
                    }
                }
            }

            if (hostFaultedFixtures > 0)
            {
                reasons.Add($"Run contains {hostFaultedFixtures} host/non-decision faulted fixture(s); cannot promote from a faulted run.");
            }

            foreach (string participantId in derived.Keys)
            {
                if (!seenBots.Contains(participantId))
                {
                    reasons.Add($"Fixture participant '{participantId}' is missing from Leaderboard.");
                }
                if (!runResult.SubmissionHashesByBotId.TryGetValue(participantId, out string? participantHash) ||
                    !ValhallaReplayEnvelope.IsValidSha256Hex(participantHash))
                {
                    reasons.Add($"Fixture participant '{participantId}' is missing a valid SHA-256 entry in SubmissionHashesByBotId.");
                }
            }

            // Re-run OpenSkillEngine in canonical FixtureIndex order to verify Leaderboard ratings & W-L-D counts
            var openSkill = new OpenSkillEngine(meta.OpenSkillConfig);
            for (int i = 0; i < runResult.Leaderboard.Count; i++)
            {
                string botId = runResult.Leaderboard[i].BotId;
                if (!string.IsNullOrWhiteSpace(botId))
                {
                    openSkill.EnsureBot(botId);
                }
            }

            IReadOnlyList<MatchFixtureResult> replaySource = fixtureIndicesValid ? orderedFixtures : runResult.Fixtures;
            for (int i = 0; i < replaySource.Count; i++)
            {
                MatchFixtureResult fx = replaySource[i];
                bool isRated = IsRatedFixture(fx, HasAnySideFault(fx));
                if (!isRated || fx.SideResults.Count == 0)
                {
                    continue;
                }

                bool allValidBotIds = true;
                var teams = new TeamPerformance[fx.SideResults.Count];
                for (int s = 0; s < fx.SideResults.Count; s++)
                {
                    SideMatchResult sr = fx.SideResults[s];
                    if (string.IsNullOrWhiteSpace(sr.BotId))
                    {
                        allValidBotIds = false;
                        reasons.Add($"Rated fixture {fx.Fixture.FixtureIndex} SideResults[{s}] has empty BotId.");
                        break;
                    }
                    teams[s] = new TeamPerformance(sr.Rank, new[] { sr.BotId });
                }

                if (allValidBotIds)
                {
                    openSkill.UpdateMatch(teams);
                }
            }

            for (int i = 0; i < runResult.Leaderboard.Count; i++)
            {
                ValidateLeaderboardEntrySummary(runResult.Leaderboard[i], derived, openSkill, meta.AnchorBotId, reasons);
            }

            if (candEntry != null)
            {
                ValidateEntryAgainstDerived(candEntry, "Candidate", derived, meta, minMatches, reasons);
                ValidateSubmissionHash(candEntry, runResult.SubmissionHashesByBotId, "Candidate", reasons);
                ValidateEntryOntologyDigest(candEntry, "Candidate", meta, reasons);
                ValidateRoleMatches(candEntry, "Candidate", meta.Roster, minMatchesPerRole, reasons);
            }

            // Per-ScenarioId completion rate scoped to candidate (and incumbent when present)
            derived.TryGetValue(candidateBotId, out DerivedBotStats? candDerived);
            DerivedBotStats? incDerived = incumbent != null && derived.TryGetValue(incumbent.BotId, out DerivedBotStats? id) ? id : null;

            var scenariosToCheck = new List<string>();
            if (requiredScenarioIds != null && requiredScenarioIds.Count > 0)
            {
                var seenScen = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < requiredScenarioIds.Count; i++)
                {
                    string s = requiredScenarioIds[i];
                    if (!string.IsNullOrWhiteSpace(s) && seenScen.Add(s))
                    {
                        scenariosToCheck.Add(s);
                    }
                }
            }
            if (scenariosToCheck.Count == 0)
            {
                var unionScen = new HashSet<string>(StringComparer.Ordinal);
                if (candDerived != null)
                {
                    foreach (string scen in candDerived.ScenarioTotals.Keys) unionScen.Add(scen);
                }
                if (incDerived != null)
                {
                    foreach (string scen in incDerived.ScenarioTotals.Keys) unionScen.Add(scen);
                }
                scenariosToCheck.AddRange(unionScen);
                scenariosToCheck.Sort(StringComparer.Ordinal);
            }

            for (int i = 0; i < scenariosToCheck.Count; i++)
            {
                string scen = scenariosToCheck[i];
                CheckParticipantCompletionRate("Candidate", candidateBotId, candDerived, scen, minCompletionRate, reasons);
                if (incumbent != null && incDerived != null)
                {
                    CheckParticipantCompletionRate("Incumbent", incumbent.BotId, incDerived, scen, minCompletionRate, reasons);
                }
            }

            double conservativeLift = incumbent == null && candEntry != null ? candEntry.ConservativeScore : double.NaN;
            if (candEntry != null && !double.IsFinite(candEntry.ConservativeScore))
            {
                reasons.Add("Candidate ConservativeScore is not finite.");
            }
            if (incumbent == null && candEntry != null && double.IsFinite(conservativeLift) && minLift > 0.0 && conservativeLift < minLift)
            {
                reasons.Add($"ConservativeScore {conservativeLift:F4} < minLift {minLift:F4} (no incumbent).");
            }

            if (incumbent != null)
            {
                if (!string.IsNullOrEmpty(incumbent.OntologyDigest) && !ValhallaReplayEnvelope.IsValidSha256Hex(incumbent.OntologyDigest))
                {
                    reasons.Add($"Incumbent OntologyDigest '{incumbent.OntologyDigest}' is not a valid 64-character lowercase SHA-256 hex digest.");
                }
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
                    ValidateEntryAgainstDerived(incEntry, "Incumbent", derived, meta, minMatches, reasons);
                    ValidateSubmissionHash(incEntry, runResult.SubmissionHashesByBotId, "Incumbent", reasons);
                    ValidateEntryOntologyDigest(incEntry, "Incumbent", meta, reasons);
                    ValidateRoleMatches(incEntry, "Incumbent", meta.Roster, minMatchesPerRole, reasons);
                    if (!string.Equals(incEntry.SourceSha256, incumbent.SourceSha256, StringComparison.Ordinal))
                    {
                        reasons.Add($"Incumbent Leaderboard SourceSha256 '{incEntry.SourceSha256}' != ChampionSlot SourceSha256 '{incumbent.SourceSha256}'.");
                    }

                    if (!unionFind.AreConnected(candidateBotId, incumbent.BotId))
                    {
                        reasons.Add($"Candidate '{candidateBotId}' and incumbent '{incumbent.BotId}' do not share a connected rated fixture graph component.");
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

        private static void ValidateLeaderboardEntrySummary(
            LeaderboardEntry entry,
            IReadOnlyDictionary<string, DerivedBotStats> derivedByBot,
            OpenSkillEngine openSkill,
            string? anchorBotId,
            List<string> reasons)
        {
            if (derivedByBot.TryGetValue(entry.BotId, out DerivedBotStats? derived))
            {
                if (derived.Matches != entry.Matches ||
                    derived.Wins != entry.Wins ||
                    derived.Losses != entry.Losses ||
                    derived.Draws != entry.Draws ||
                    derived.Disqualified != entry.Disqualified ||
                    derived.Faulted != entry.Faulted ||
                    derived.DecisionCalls != entry.DecisionCalls ||
                    !RoleCountsEqual(derived.RoleCounts, entry.RoleCounts))
                {
                    reasons.Add($"Leaderboard '{entry.BotId}' summary counts (M={entry.Matches}, W-L-D={entry.Wins}-{entry.Losses}-{entry.Draws}, DQ={entry.Disqualified}, F={entry.Faulted}, Calls={entry.DecisionCalls}) do not match derived fixture telemetry.");
                }

                double expectedAvgCpuMs = derived.DecisionCalls > 0
                    ? (derived.DecisionStopwatchTicks * 1000.0 / Stopwatch.Frequency) / derived.DecisionCalls
                    : 0.0;
                if (!double.IsFinite(entry.AvgCpuMs) || !double.IsFinite(entry.MaxCpuMs) ||
                    Math.Abs(entry.AvgCpuMs - expectedAvgCpuMs) > 1e-6 ||
                    Math.Abs(entry.MaxCpuMs - derived.MaxCpuMs) > 1e-6)
                {
                    reasons.Add($"Leaderboard '{entry.BotId}' CPU telemetry (AvgCpuMs={entry.AvgCpuMs:F6}, MaxCpuMs={entry.MaxCpuMs:F6}) does not match derived fixture telemetry (Avg={expectedAvgCpuMs:F6}, Max={derived.MaxCpuMs:F6}).");
                }
            }
            else if (entry.Matches != 0 || entry.Wins != 0 || entry.Losses != 0 || entry.Draws != 0 ||
                     entry.Disqualified != 0 || entry.Faulted != 0 || entry.DecisionCalls != 0 || entry.RoleCounts.Count != 0 ||
                     !double.IsFinite(entry.AvgCpuMs) || !double.IsFinite(entry.MaxCpuMs) ||
                     entry.AvgCpuMs != 0.0 || entry.MaxCpuMs != 0.0)
            {
                reasons.Add($"Leaderboard '{entry.BotId}' reports non-zero telemetry with zero fixture appearances.");
            }

            if (!double.IsFinite(entry.Mu) || !double.IsFinite(entry.Sigma) || entry.Sigma <= 0.0 ||
                !double.IsFinite(entry.ConservativeScore) || !double.IsFinite(entry.Elo))
            {
                reasons.Add($"Leaderboard '{entry.BotId}' OpenSkill/Elo ratings must be finite with Sigma > 0 (Mu={entry.Mu}, Sigma={entry.Sigma}, Conservative={entry.ConservativeScore}, Elo={entry.Elo}).");
                return;
            }

            if (!string.IsNullOrWhiteSpace(entry.BotId))
            {
                SkillRating expected = openSkill.GetRating(entry.BotId);
                double expectedConservative = openSkill.GetConservativeMu(entry.BotId);
                double expectedElo = openSkill.GetElo(entry.BotId, anchorBotId);
                if (Math.Abs(entry.Mu - expected.Mu) > 1e-4 ||
                    Math.Abs(entry.Sigma - expected.Sigma) > 1e-4 ||
                    Math.Abs(entry.ConservativeScore - expectedConservative) > 1e-4 ||
                    Math.Abs(entry.Elo - expectedElo) > 1e-3)
                {
                    reasons.Add(
                        $"Leaderboard '{entry.BotId}' OpenSkill/Elo ratings (Mu={entry.Mu:F6}, Sigma={entry.Sigma:F6}, Conservative={entry.ConservativeScore:F6}, Elo={entry.Elo:F3}) " +
                        $"do not match recomputed fixture ratings (Mu={expected.Mu:F6}, Sigma={expected.Sigma:F6}, Conservative={expectedConservative:F6}, Elo={expectedElo:F3}).");
                }
            }
        }

        private static void ValidateRoleMatches(
            LeaderboardEntry entry,
            string label,
            VerseRosterSpec roster,
            int minMatchesPerRole,
            List<string> reasons)
        {
            if (roster.IsSymmetric)
            {
                return;
            }
            for (int r = 0; r < roster.DistinctRoles.Count; r++)
            {
                string role = roster.DistinctRoles[r];
                int roleCount = entry.RoleCounts.TryGetValue(role, out int c) ? c : 0;
                if (roleCount < minMatchesPerRole)
                {
                    reasons.Add($"{label} role '{role}' match count {roleCount} < minMatchesPerRole {minMatchesPerRole}.");
                }
            }
        }

        private static void ValidateEntryAgainstDerived(
            LeaderboardEntry entry,
            string label,
            IReadOnlyDictionary<string, DerivedBotStats> derivedByBot,
            BenchmarkRunMetadata meta,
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
            if (!double.IsFinite(entry.Mu) || !double.IsFinite(entry.Sigma) || entry.Sigma <= 0.0)
            {
                reasons.Add($"{label} '{entry.BotId}' Mu/Sigma must be finite with Sigma > 0 (Mu={entry.Mu}, Sigma={entry.Sigma}).");
            }
            else if (!double.IsFinite(entry.ConservativeScore) ||
                     Math.Abs(entry.ConservativeScore - (entry.Mu - 3.0 * entry.Sigma)) > 1e-6)
            {
                reasons.Add($"{label} '{entry.BotId}' ConservativeScore ({entry.ConservativeScore}) does not match Mu - 3 * Sigma ({entry.Mu - 3.0 * entry.Sigma}).");
            }

            if (!derivedByBot.TryGetValue(entry.BotId, out DerivedBotStats? derived))
            {
                reasons.Add($"{label} '{entry.BotId}' has zero fixture appearances.");
                return;
            }

            if (derived.Matches != entry.Matches ||
                derived.Wins != entry.Wins ||
                derived.Losses != entry.Losses ||
                derived.Draws != entry.Draws ||
                derived.Disqualified != entry.Disqualified ||
                derived.Faulted != entry.Faulted ||
                derived.DecisionCalls != entry.DecisionCalls ||
                !RoleCountsEqual(derived.RoleCounts, entry.RoleCounts))
            {
                reasons.Add($"{label} '{entry.BotId}' Leaderboard counts do not match derived fixture telemetry.");
            }

            if (derived.HasZeroDecisionCompletedFixture)
            {
                reasons.Add($"{label} '{entry.BotId}' had a 0-tick completed or timeout fixture or 0 DecisionCalls in a completed/timeout non-forfeited fixture.");
            }
            if (derived.PostWarmupDecisionCalls <= 0)
            {
                reasons.Add($"{label} '{entry.BotId}' had 0 post-warmup DecisionCalls (cannot verify CPU compliance).");
            }
            else if (meta.CpuBudgetMs > 0.0)
            {
                double postWarmupAvgCpuMs = (derived.PostWarmupDecisionStopwatchTicks * 1000.0 / Stopwatch.Frequency) / derived.PostWarmupDecisionCalls;
                if (!double.IsFinite(postWarmupAvgCpuMs) || postWarmupAvgCpuMs < 0.0 || postWarmupAvgCpuMs > meta.CpuBudgetMs)
                {
                    reasons.Add($"{label} '{entry.BotId}' post-warmup AvgCpuMs ({postWarmupAvgCpuMs:F4} ms) is invalid or exceeds CpuBudgetMs ({meta.CpuBudgetMs:F4} ms).");
                }
            }
        }

        private static void ValidateEntryOntologyDigest(
            LeaderboardEntry entry,
            string label,
            BenchmarkRunMetadata meta,
            List<string> reasons)
        {
            if (!string.IsNullOrEmpty(entry.OntologyDigest) && !ValhallaReplayEnvelope.IsValidSha256Hex(entry.OntologyDigest))
            {
                reasons.Add($"{label} '{entry.BotId}' OntologyDigest '{entry.OntologyDigest}' is not a valid 64-character lowercase SHA-256 hex digest.");
            }
            if (entry.SourceKind == SubmissionKind.PolicyDsl)
            {
                if (string.IsNullOrWhiteSpace(meta.OntologyDigest))
                {
                    reasons.Add("OntologyDigest must be non-empty when evaluating SubmissionKind.PolicyDsl.");
                }
                if (string.IsNullOrWhiteSpace(entry.OntologyDigest))
                {
                    reasons.Add($"{label} '{entry.BotId}' (PolicyDsl) is missing BotEntryMeta.OntologyDigest.");
                }
                else if (!string.IsNullOrWhiteSpace(meta.OntologyDigest) &&
                         !string.Equals(entry.OntologyDigest, meta.OntologyDigest, StringComparison.Ordinal))
                {
                    reasons.Add($"{label} '{entry.BotId}' OntologyDigest '{entry.OntologyDigest}' != run OntologyDigest '{meta.OntologyDigest}'.");
                }
            }
            else if (!string.IsNullOrWhiteSpace(entry.OntologyDigest) &&
                     !string.Equals(entry.OntologyDigest, meta.OntologyDigest, StringComparison.Ordinal))
            {
                reasons.Add($"{label} '{entry.BotId}' OntologyDigest '{entry.OntologyDigest}' != run OntologyDigest '{meta.OntologyDigest}'.");
            }
        }

        private static void CheckParticipantCompletionRate(
            string label,
            string botId,
            DerivedBotStats? stats,
            string scenarioId,
            double minCompletionRate,
            List<string> reasons)
        {
            int total = 0;
            int completed = 0;
            if (stats != null && stats.ScenarioTotals.TryGetValue(scenarioId, out int t))
            {
                total = t;
                stats.ScenarioCompleted.TryGetValue(scenarioId, out completed);
            }
            if (total <= 0)
            {
                reasons.Add($"{label} '{botId}' has 0 fixtures in scenario '{scenarioId}'.");
                return;
            }
            double rate = completed / (double)total;
            if (rate + 1e-12 < minCompletionRate)
            {
                reasons.Add($"{label} '{botId}' scenario '{scenarioId}' completion rate {rate:F3} < {minCompletionRate:F3}.");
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

        private static bool HasAnySideFault(MatchFixtureResult fx)
        {
            for (int s = 0; s < fx.SideResults.Count; s++)
            {
                if (fx.SideResults[s].Faulted)
                {
                    return true;
                }
            }
            return false;
        }

        private static bool IsRatedFixture(MatchFixtureResult fx, bool hasSideFault)
        {
            return (fx.EndReason == MatchEndReason.Completed || fx.EndReason == MatchEndReason.Timeout) &&
                   !fx.HasCpuForfeit &&
                   !hasSideFault &&
                   fx.TickCount > 0;
        }

        private sealed class DerivedBotStats
        {
            public int Matches;
            public int Wins;
            public int Losses;
            public int Draws;
            public int Disqualified;
            public int Faulted;
            public long DecisionStopwatchTicks;
            public long DecisionCalls;
            public long PostWarmupDecisionStopwatchTicks;
            public long PostWarmupDecisionCalls;
            public double MaxCpuMs;
            public bool HasZeroDecisionCompletedFixture;
            public readonly Dictionary<string, int> RoleCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            public readonly Dictionary<string, int> ScenarioTotals = new Dictionary<string, int>(StringComparer.Ordinal);
            public readonly Dictionary<string, int> ScenarioCompleted = new Dictionary<string, int>(StringComparer.Ordinal);
        }

        private sealed class BotUnionFind
        {
            private readonly Dictionary<string, string> _parent = new Dictionary<string, string>(StringComparer.Ordinal);

            public void Ensure(string botId)
            {
                if (!_parent.ContainsKey(botId))
                {
                    _parent[botId] = botId;
                }
            }

            public string Find(string botId)
            {
                string root = botId;
                while (_parent.TryGetValue(root, out string? p) && !string.Equals(p, root, StringComparison.Ordinal))
                {
                    root = p;
                }
                string cur = botId;
                while (_parent.TryGetValue(cur, out string? p) && !string.Equals(p, root, StringComparison.Ordinal))
                {
                    _parent[cur] = root;
                    cur = p;
                }
                return root;
            }

            public void Union(string a, string b)
            {
                Ensure(a);
                Ensure(b);
                string ra = Find(a);
                string rb = Find(b);
                if (!string.Equals(ra, rb, StringComparison.Ordinal))
                {
                    _parent[rb] = ra;
                }
            }

            public bool AreConnected(string a, string b)
            {
                return _parent.ContainsKey(a) && _parent.ContainsKey(b) &&
                       string.Equals(Find(a), Find(b), StringComparison.Ordinal);
            }
        }
    }
}
