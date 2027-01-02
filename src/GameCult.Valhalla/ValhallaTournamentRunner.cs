using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace GameCult.Valhalla
{
    /// <summary>
    /// Parallel tournament orchestrator executing scheduled <see cref="MatchFixture"/> lists
    /// and updating <see cref="OpenSkillEngine"/> ratings in canonical <see cref="MatchFixture.FixtureIndex"/> order.
    /// </summary>
    public static class ValhallaTournamentRunner
    {
        private static readonly IReadOnlyDictionary<string, double> EmptyMetrics =
            new Dictionary<string, double>(0, StringComparer.Ordinal);

        /// <summary>
        /// Executes a tournament across <paramref name="seeds"/> and <paramref name="botIds"/>.
        /// </summary>
        public static BenchmarkRunResult Run<TBrain>(
            string runId,
            BenchmarkTrack track,
            VerseConfig config,
            IReadOnlyList<ScenarioSeedSpec> seeds,
            IReadOnlyList<string> botIds,
            IReadOnlyDictionary<string, BotEntryMeta> botMetadata,
            Func<IVerseHost<TBrain>> hostFactory,
            Func<string, TBrain> brainFactory,
            DateTimeOffset timestampUtc,
            int mirrors = 4,
            bool captureReplays = false,
            int maxParallelism = 1,
            string? anchorBotId = null,
            OpenSkillConfig? openSkillConfig = null,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(runId)) throw new ArgumentException("RunId cannot be null or whitespace.", nameof(runId));
            if (!Enum.IsDefined(typeof(BenchmarkTrack), track)) throw new ArgumentOutOfRangeException(nameof(track));
            if (config == null) throw new ArgumentNullException(nameof(config));
            if (seeds == null) throw new ArgumentNullException(nameof(seeds));
            if (seeds.Count == 0) throw new ArgumentException("At least one seed is required.", nameof(seeds));
            if (botIds == null) throw new ArgumentNullException(nameof(botIds));
            if (botIds.Count == 0) throw new ArgumentException("At least one botId is required.", nameof(botIds));
            if (botMetadata == null) throw new ArgumentNullException(nameof(botMetadata));
            if (hostFactory == null) throw new ArgumentNullException(nameof(hostFactory));
            if (brainFactory == null) throw new ArgumentNullException(nameof(brainFactory));
            if (mirrors < 1) throw new ArgumentOutOfRangeException(nameof(mirrors), "Mirrors must be >= 1.");
            if (maxParallelism < 1) throw new ArgumentOutOfRangeException(nameof(maxParallelism), "MaxParallelism must be >= 1.");
            if (openSkillConfig != null)
            {
                OpenSkillEngine.ValidateConfig(openSkillConfig, nameof(openSkillConfig));
            }

            cancellationToken.ThrowIfCancellationRequested();

            int actualMirrors = Math.Min(mirrors, config.Roster.SideCount);
            IReadOnlyList<MatchFixture> fixtures = TournamentScheduler.BuildSchedule(seeds, botIds, config.Roster, mirrors);

            var submissionHashesByBotId = new Dictionary<string, string>(botIds.Count, StringComparer.Ordinal);
            for (int i = 0; i < botIds.Count; i++)
            {
                string botId = botIds[i];
                if (!botMetadata.TryGetValue(botId, out BotEntryMeta? meta) || meta is null)
                {
                    throw new KeyNotFoundException($"Missing BotEntryMeta for competitor '{botId}'.");
                }
                submissionHashesByBotId[botId] = meta.SourceSha256;
            }

            var fixtureResults = new MatchFixtureResult[fixtures.Count];
            int effectiveParallelism = Math.Min(maxParallelism, Math.Max(1, fixtures.Count));

            if (effectiveParallelism == 1)
            {
                IVerseHost<TBrain> host = CreateValidatedHost(hostFactory, config);
                try
                {
                    for (int idx = 0; idx < fixtures.Count; idx++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        fixtureResults[idx] = ExecuteFixture(host, fixtures[idx], brainFactory, submissionHashesByBotId, captureReplays, cancellationToken);
                    }
                }
                finally
                {
                    (host as IDisposable)?.Dispose();
                }
            }
            else
            {
                try
                {
                    Parallel.For(
                        0,
                        fixtures.Count,
                        new ParallelOptions
                        {
                            MaxDegreeOfParallelism = effectiveParallelism,
                            CancellationToken = cancellationToken
                        },
                        () => CreateValidatedHost(hostFactory, config),
                        (idx, _, host) =>
                        {
                            fixtureResults[idx] = ExecuteFixture(host, fixtures[idx], brainFactory, submissionHashesByBotId, captureReplays, cancellationToken);
                            return host;
                        },
                        host => (host as IDisposable)?.Dispose());
                }
                catch (AggregateException agEx)
                {
                    AggregateException flattened = agEx.Flatten();
                    OperationCanceledException? firstOce = null;
                    bool hasNonOce = false;
                    for (int i = 0; i < flattened.InnerExceptions.Count; i++)
                    {
                        if (flattened.InnerExceptions[i] is OperationCanceledException oce)
                        {
                            firstOce ??= oce;
                        }
                        else
                        {
                            hasNonOce = true;
                            break;
                        }
                    }

                    if (!hasNonOce && firstOce != null)
                    {
                        ExceptionDispatchInfo.Capture(firstOce).Throw();
                    }

                    throw;
                }
            }

            // Canonical FixtureIndex OpenSkill rating pass
            var os = new OpenSkillEngine(openSkillConfig);
            for (int i = 0; i < botIds.Count; i++)
            {
                os.EnsureBot(botIds[i]);
            }

            var warnings = new List<string>();
            var stats = new Dictionary<string, BotAccumulator>(botIds.Count, StringComparer.Ordinal);
            for (int i = 0; i < botIds.Count; i++)
            {
                stats[botIds[i]] = new BotAccumulator();
            }
            if (!string.IsNullOrWhiteSpace(anchorBotId) && !stats.ContainsKey(anchorBotId!))
            {
                warnings.Add($"AnchorBotId '{anchorBotId}' was not found in the tournament roster; Elo ratings fall back to InitialMu.");
            }

            for (int i = 0; i < fixtureResults.Length; i++)
            {
                MatchFixtureResult res = fixtureResults[i];
                bool hasAnySideFault = false;
                for (int s = 0; s < res.SideResults.Count; s++)
                {
                    if (res.SideResults[s].Faulted)
                    {
                        hasAnySideFault = true;
                        break;
                    }
                }
                bool isHostFault = res.EndReason == MatchEndReason.Faulted && !hasAnySideFault;
                bool hasCpuForfeit = res.HasCpuForfeit;
                bool ratedMatch = (res.EndReason == MatchEndReason.Completed || res.EndReason == MatchEndReason.Timeout) &&
                                  !hasCpuForfeit &&
                                  !hasAnySideFault &&
                                  res.TickCount > 0;

                if (ratedMatch)
                {
                    var teams = new TeamPerformance[res.SideResults.Count];
                    for (int s = 0; s < res.SideResults.Count; s++)
                    {
                        SideMatchResult sr = res.SideResults[s];
                        teams[s] = new TeamPerformance(sr.Rank, new[] { sr.BotId });
                    }
                    os.UpdateMatch(teams);
                }
                else if (hasCpuForfeit && res.EndReason == MatchEndReason.Faulted)
                {
                    warnings.Add($"Fixture {res.Fixture.FixtureIndex} ({res.Fixture.ScenarioId}:{res.Fixture.Seed}) had a CPU-forfeited side and ended with {res.EndReason} and was excluded from OpenSkill.");
                }
                else if (hasCpuForfeit && res.EndReason != MatchEndReason.Disqualified)
                {
                    warnings.Add($"Fixture {res.Fixture.FixtureIndex} ({res.Fixture.ScenarioId}:{res.Fixture.Seed}) had a CPU-forfeited side and was excluded from OpenSkill.");
                }
                else if ((res.EndReason == MatchEndReason.Completed || res.EndReason == MatchEndReason.Timeout) && (hasAnySideFault || res.TickCount <= 0))
                {
                    warnings.Add($"Fixture {res.Fixture.FixtureIndex} ({res.Fixture.ScenarioId}:{res.Fixture.Seed}) ended with {res.EndReason} (TickCount={res.TickCount}, SideFault={hasAnySideFault}) and was excluded from OpenSkill.");
                }
                else
                {
                    warnings.Add($"Fixture {res.Fixture.FixtureIndex} ({res.Fixture.ScenarioId}:{res.Fixture.Seed}) ended with {res.EndReason} and was excluded from OpenSkill.");
                }

                int minRank = int.MaxValue;
                int minRankCount = 0;
                if (ratedMatch)
                {
                    for (int s = 0; s < res.SideResults.Count; s++)
                    {
                        int r = res.SideResults[s].Rank;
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

                for (int s = 0; s < res.SideResults.Count; s++)
                {
                    SideMatchResult sr = res.SideResults[s];
                    BotAccumulator acc = stats[sr.BotId];
                    acc.Matches++;
                    if (!acc.RoleCounts.TryGetValue(sr.RoleId, out int rc))
                    {
                        rc = 0;
                    }
                    acc.RoleCounts[sr.RoleId] = rc + 1;

                    if (sr.Disqualified) acc.Disqualified++;
                    if (sr.Faulted) acc.Faulted++;
                    if (isHostFault) acc.HostFaults++;
                    acc.DecisionStopwatchTicks += sr.DecisionStopwatchTicks;
                    acc.DecisionCalls += sr.DecisionCalls;
                    acc.PostWarmupDecisionStopwatchTicks += sr.PostWarmupDecisionStopwatchTicks;
                    acc.PostWarmupDecisionCalls += sr.PostWarmupDecisionCalls;
                    if (sr.MaxDecisionMs > acc.MaxCpuMs)
                    {
                        acc.MaxCpuMs = sr.MaxDecisionMs;
                    }

                    if (ratedMatch)
                    {
                        if (sr.Rank == minRank)
                        {
                            if (minRankCount == 1) acc.Wins++;
                            else acc.Draws++;
                        }
                        else
                        {
                            acc.Losses++;
                        }
                    }

                    foreach (KeyValuePair<string, double> kvp in sr.Metrics)
                    {
                        acc.MetricSums.TryGetValue(kvp.Key, out double sum);
                        acc.MetricCounts.TryGetValue(kvp.Key, out int cnt);
                        acc.MetricSums[kvp.Key] = sum + kvp.Value;
                        acc.MetricCounts[kvp.Key] = cnt + 1;
                    }
                }
            }

            var leaderboard = new LeaderboardEntry[botIds.Count];
            for (int i = 0; i < botIds.Count; i++)
            {
                string botId = botIds[i];
                BotEntryMeta meta = botMetadata[botId];
                BotAccumulator acc = stats[botId];

                double avgCpuMs = acc.DecisionCalls > 0
                    ? (acc.DecisionStopwatchTicks * 1000.0 / Stopwatch.Frequency) / acc.DecisionCalls
                    : 0.0;
                double postWarmupAvgCpuMs = acc.PostWarmupDecisionCalls > 0
                    ? (acc.PostWarmupDecisionStopwatchTicks * 1000.0 / Stopwatch.Frequency) / acc.PostWarmupDecisionCalls
                    : 0.0;

                CompetitorStatus status = ClassifyCompetitorStatus(acc, postWarmupAvgCpuMs, config);
                if (status != CompetitorStatus.Ok)
                {
                    warnings.Add($"Competitor '{botId}' finished with status {status}.");
                }

                SkillRating rating = os.GetRating(botId);
                double conservativeScore = os.GetConservativeMu(botId);
                double elo = os.GetElo(botId, anchorBotId);

                var avgMetrics = new Dictionary<string, double>(acc.MetricSums.Count, StringComparer.Ordinal);
                foreach (KeyValuePair<string, double> kvp in acc.MetricSums)
                {
                    int cnt = acc.MetricCounts[kvp.Key];
                    avgMetrics[kvp.Key] = cnt > 0 ? kvp.Value / cnt : 0.0;
                }

                leaderboard[i] = new LeaderboardEntry(
                    botId: botId,
                    architectureId: meta.ArchitectureId,
                    strategyId: meta.StrategyId,
                    sourceKind: meta.SourceKind,
                    sourceSha256: meta.SourceSha256,
                    status: status,
                    matches: acc.Matches,
                    wins: acc.Wins,
                    losses: acc.Losses,
                    draws: acc.Draws,
                    disqualified: acc.Disqualified,
                    faulted: acc.Faulted,
                    decisionCalls: acc.DecisionCalls,
                    avgCpuMs: avgCpuMs,
                    maxCpuMs: acc.MaxCpuMs,
                    conservativeScore: conservativeScore,
                    elo: elo,
                    mu: rating.Mu,
                    sigma: rating.Sigma,
                    roleCounts: acc.RoleCounts,
                    metrics: avgMetrics,
                    ontologyDigest: meta.OntologyDigest);
            }

            Array.Sort(leaderboard, static (a, b) =>
            {
                int scoreCmp = b.ConservativeScore.CompareTo(a.ConservativeScore);
                return scoreCmp != 0 ? scoreCmp : string.CompareOrdinal(a.BotId, b.BotId);
            });

            var metadata = new BenchmarkRunMetadata(
                runId: runId,
                timestampUtc: timestampUtc,
                track: track,
                verseId: config.VerseId,
                leagueId: config.LeagueId,
                verseRev: config.Revision,
                codeRev: config.CodeRev,
                catalogRev: config.CatalogRev,
                ontologyDigest: config.OntologyDigest,
                hostClass: config.HostClass,
                cpuBudgetMs: config.CpuBudgetMs,
                cpuPolicy: config.CpuPolicy,
                roster: config.Roster,
                anchorBotId: anchorBotId,
                fixtureCount: fixtures.Count,
                seedCount: seeds.Count,
                mirrors: actualMirrors,
                cpuWarmupCalls: config.CpuWarmupCalls,
                cpuConsecutiveViolationsToForfeit: config.CpuConsecutiveViolationsToForfeit,
                openSkillConfig: openSkillConfig);

            return new BenchmarkRunResult(
                metadata: metadata,
                leaderboard: leaderboard,
                fixtures: fixtureResults,
                submissionHashesByBotId: submissionHashesByBotId,
                warnings: warnings);
        }

        private static IVerseHost<TBrain> CreateValidatedHost<TBrain>(Func<IVerseHost<TBrain>> hostFactory, VerseConfig config)
        {
            IVerseHost<TBrain> host = hostFactory() ?? throw new InvalidOperationException("hostFactory returned null.");
            if (!config.Equals(host.Config))
            {
                (host as IDisposable)?.Dispose();
                throw new InvalidOperationException("Worker host.Config does not equal tournament VerseConfig.");
            }
            return host;
        }

        private static MatchFixtureResult ExecuteFixture<TBrain>(
            IVerseHost<TBrain> host,
            MatchFixture fixture,
            Func<string, TBrain> brainFactory,
            IReadOnlyDictionary<string, string> hashesByBotId,
            bool captureReplays,
            CancellationToken cancellationToken)
        {
            int sideCount = fixture.SideBotIds.Length;
            var brains = new TBrain[sideCount];
            var subHashes = new string[sideCount];
            MatchFixtureResult? result = null;
            Exception? primaryException = null;
            int failedFactorySide = -1;
            string? factoryFaultMessage = null;

            try
            {
                for (int s = 0; s < sideCount; s++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string botId = fixture.SideBotIds[s];
                    try
                    {
                        brains[s] = brainFactory(botId);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        failedFactorySide = s;
                        factoryFaultMessage = ex.Message;
                        break;
                    }
                    subHashes[s] = hashesByBotId[botId];
                }

                if (failedFactorySide >= 0)
                {
                    var sideResults = new SideMatchResult[sideCount];
                    for (int s = 0; s < sideCount; s++)
                    {
                        bool isFaulted = s == failedFactorySide;
                        sideResults[s] = new SideMatchResult(
                            sideId: s,
                            roleId: fixture.Sides[s].RoleId,
                            unitCount: fixture.Sides[s].UnitCount,
                            botId: fixture.SideBotIds[s],
                            rank: 1,
                            disqualified: false,
                            faulted: isFaulted,
                            faultMessage: isFaulted ? factoryFaultMessage : null,
                            decisionStopwatchTicks: 0L,
                            decisionCalls: 0L,
                            maxDecisionMs: 0.0,
                            metrics: EmptyMetrics);
                    }

                    result = new MatchFixtureResult(
                        fixture: fixture,
                        endReason: MatchEndReason.Faulted,
                        simTime: 0.0,
                        tickCount: 0L,
                        finalDigest: 0UL,
                        faultMessage: factoryFaultMessage,
                        sideResults: sideResults,
                        replay: null);
                }
                else
                {
                    result = ValhallaMatchRunner.Run(
                        host: host,
                        fixture: fixture,
                        sideBrains: brains,
                        captureReplay: captureReplays,
                        submissionHashes: subHashes,
                        cancellationToken: cancellationToken);
                }
            }
            catch (Exception ex)
            {
                primaryException = ex;
                throw;
            }
            finally
            {
                Dictionary<int, string>? disposeFailures = null;
                OperationCanceledException? disposeCancellation = null;
                for (int s = 0; s < sideCount; s++)
                {
                    if (brains[s] is IDisposable disposable)
                    {
                        try
                        {
                            disposable.Dispose();
                        }
                        catch (OperationCanceledException oce) when (cancellationToken.IsCancellationRequested)
                        {
                            disposeCancellation ??= oce;
                        }
                        catch (Exception ex)
                        {
                            disposeFailures ??= new Dictionary<int, string>();
                            disposeFailures[s] = ex.Message;
                        }
                    }
                }

                if (primaryException == null && disposeCancellation != null)
                {
                    ExceptionDispatchInfo.Capture(disposeCancellation).Throw();
                }

                if (primaryException == null && disposeFailures != null && result != null)
                {
                    var updatedSides = new SideMatchResult[result.SideResults.Count];
                    string? firstDisposeError = null;
                    for (int s = 0; s < result.SideResults.Count; s++)
                    {
                        SideMatchResult orig = result.SideResults[s];
                        if (disposeFailures.TryGetValue(s, out string? disposeMsg))
                        {
                            firstDisposeError ??= disposeMsg;
                            updatedSides[s] = new SideMatchResult(
                                orig.SideId,
                                orig.RoleId,
                                orig.UnitCount,
                                orig.BotId,
                                orig.Rank,
                                orig.Disqualified,
                                faulted: true,
                                faultMessage: orig.Faulted ? orig.FaultMessage : disposeMsg,
                                orig.DecisionStopwatchTicks,
                                orig.DecisionCalls,
                                orig.MaxDecisionMs,
                                orig.Metrics,
                                orig.PostWarmupDecisionStopwatchTicks,
                                orig.PostWarmupDecisionCalls);
                        }
                        else
                        {
                            updatedSides[s] = orig;
                        }
                    }

                    ValhallaReplayEnvelope? updatedReplay = result.Replay == null
                        ? null
                        : new ValhallaReplayEnvelope(
                            verseId: result.Replay.VerseId,
                            verseRev: result.Replay.VerseRev,
                            leagueId: result.Replay.LeagueId,
                            codeRev: result.Replay.CodeRev,
                            catalogRev: result.Replay.CatalogRev,
                            ontologyDigest: result.Replay.OntologyDigest,
                            scenarioId: result.Replay.ScenarioId,
                            seed: result.Replay.Seed,
                            variantTag: result.Replay.VariantTag,
                            roster: result.Replay.Roster,
                            sideBotIds: result.Replay.SideBotIds,
                            endReason: MatchEndReason.Faulted,
                            maxSimSeconds: result.Replay.MaxSimSeconds,
                            simTime: result.Replay.SimTime,
                            tickCount: result.Replay.TickCount,
                            fixedDt: result.Replay.FixedDt,
                            cpuBudgetMs: result.Replay.CpuBudgetMs,
                            cpuPolicy: result.Replay.CpuPolicy,
                            hostClass: result.Replay.HostClass,
                            submissionHashes: result.Replay.SubmissionHashes,
                            commandFrames: result.Replay.CommandFrames,
                            digestFrames: result.Replay.DigestFrames,
                            systemEvents: result.Replay.SystemEvents,
                            finalDigest: result.Replay.FinalDigest,
                            cpuWarmupCalls: result.Replay.CpuWarmupCalls,
                            cpuConsecutiveViolationsToForfeit: result.Replay.CpuConsecutiveViolationsToForfeit);

                    result = new MatchFixtureResult(
                        result.Fixture,
                        MatchEndReason.Faulted,
                        result.SimTime,
                        result.TickCount,
                        result.FinalDigest,
                        result.FaultMessage ?? firstDisposeError,
                        updatedSides,
                        updatedReplay);
                }
            }

            return result!;
        }

        private static CompetitorStatus ClassifyCompetitorStatus(BotAccumulator acc, double postWarmupAvgCpuMs, VerseConfig config)
        {
            if (acc.Faulted > 0 || acc.HostFaults > 0)
            {
                return CompetitorStatus.Faulted;
            }
            if (acc.Disqualified > 0 ||
                (config.CpuBudgetMs > 0.0 &&
                 acc.PostWarmupDecisionCalls > 0 &&
                 (config.CpuPolicy == CpuBudgetPolicy.AbortMatch || config.CpuPolicy == CpuBudgetPolicy.ForfeitSide) &&
                 postWarmupAvgCpuMs > config.CpuBudgetMs))
            {
                return CompetitorStatus.DisqualifiedCpu;
            }
            if (config.CpuPolicy == CpuBudgetPolicy.Advisory &&
                config.CpuBudgetMs > 0.0 &&
                acc.PostWarmupDecisionCalls > 0 &&
                postWarmupAvgCpuMs > config.CpuBudgetMs)
            {
                return CompetitorStatus.CpuBudgetExceeded;
            }
            if (acc.DecisionCalls == 0)
            {
                return CompetitorStatus.NoDecisions;
            }
            return CompetitorStatus.Ok;
        }

        private sealed class BotAccumulator
        {
            public int Matches;
            public int Wins;
            public int Losses;
            public int Draws;
            public int Disqualified;
            public int Faulted;
            public int HostFaults;
            public long DecisionStopwatchTicks;
            public long DecisionCalls;
            public long PostWarmupDecisionStopwatchTicks;
            public long PostWarmupDecisionCalls;
            public double MaxCpuMs;
            public readonly Dictionary<string, int> RoleCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            public readonly Dictionary<string, double> MetricSums = new Dictionary<string, double>(StringComparer.Ordinal);
            public readonly Dictionary<string, int> MetricCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        }
    }
}
