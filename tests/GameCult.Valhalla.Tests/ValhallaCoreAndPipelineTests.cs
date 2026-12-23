using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using FluentAssertions;
using NUnit.Framework;

namespace GameCult.Valhalla.Tests
{
    [TestFixture]
    public sealed class ValhallaCoreAndPipelineTests
    {
        private static string Sha(string tag) => BotEntryMeta.ComputeBuiltInHash(tag);

        private static int CountConnectedComponents(IReadOnlyList<string> botIds, IReadOnlyList<MatchFixture> fixtures)
        {
            var idxByBot = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < botIds.Count; i++) idxByBot[botIds[i]] = i;

            int[] parent = new int[botIds.Count];
            for (int i = 0; i < parent.Length; i++) parent[i] = i;

            int Find(int x)
            {
                while (parent[x] != x)
                {
                    parent[x] = parent[parent[x]];
                    x = parent[x];
                }
                return x;
            }

            foreach (MatchFixture fx in fixtures)
            {
                int root0 = Find(idxByBot[fx.SideBotIds[0]]);
                for (int s = 1; s < fx.SideBotIds.Length; s++)
                {
                    int r = Find(idxByBot[fx.SideBotIds[s]]);
                    if (r != root0) parent[r] = root0;
                }
            }

            var roots = new HashSet<int>();
            for (int i = 0; i < parent.Length; i++) roots.Add(Find(i));
            return roots.Count;
        }

        [Test]
        public void S1_Scheduler_UnionFindAllDiffConnectivity_DupBotRejection_AndAsymmetricRoleBalance()
        {
            // b=4, k=2, f=3 -> connected
            var bots4 = new[] { "b0", "b1", "b2", "b3" };
            var seeds3 = new[] { new ScenarioSeedSpec("s", 1), new ScenarioSeedSpec("s", 2), new ScenarioSeedSpec("s", 3) };
            CountConnectedComponents(bots4, TournamentScheduler.BuildSchedule(seeds3, bots4, VerseRosterSpec.Symmetric(2), mirrors: 1)).Should().Be(1);

            // b=6, k=2, f=5 -> connected
            var bots6 = new[] { "b0", "b1", "b2", "b3", "b4", "b5" };
            var seeds5 = Enumerable.Range(1, 5).Select(i => new ScenarioSeedSpec("s", i)).ToArray();
            CountConnectedComponents(bots6, TournamentScheduler.BuildSchedule(seeds5, bots6, VerseRosterSpec.Symmetric(2), mirrors: 1)).Should().Be(1);

            // b=8, k=4, f=3 -> connected
            var bots8 = Enumerable.Range(0, 8).Select(i => $"b{i}").ToArray();
            CountConnectedComponents(bots8, TournamentScheduler.BuildSchedule(seeds3, bots8, VerseRosterSpec.Symmetric(4), mirrors: 1)).Should().Be(1);

            // b=9, k=3, f=4 -> connected
            var bots9 = Enumerable.Range(0, 9).Select(i => $"b{i}").ToArray();
            var seeds4 = Enumerable.Range(1, 4).Select(i => new ScenarioSeedSpec("s", i)).ToArray();
            CountConnectedComponents(bots9, TournamentScheduler.BuildSchedule(seeds4, bots9, VerseRosterSpec.Symmetric(3), mirrors: 1)).Should().Be(1);

            // Duplicate botId rejected
            Assert.Throws<ArgumentException>(() =>
                TournamentScheduler.BuildSchedule(seeds3, new[] { "a", "b", "a" }, VerseRosterSpec.Symmetric(2)));

            // Asymmetric [convoy, convoy, raider] with mirrors < SideCount balances roles across all bots
            var escortRoster = VerseRosterSpec.Asymmetric(
                new SideSpec("convoy", 2),
                new SideSpec("convoy", 2),
                new SideSpec("raider", 1));
            escortRoster.IsSymmetric.Should().BeFalse();
            escortRoster.TotalUnits.Should().Be(5);
            escortRoster.DistinctRoles.Should().Equal("convoy", "raider");

            var bots3 = new[] { "alpha", "beta", "gamma" };
            IReadOnlyList<MatchFixture> asymFixtures = TournamentScheduler.BuildSchedule(seeds3, bots3, escortRoster, mirrors: 2);
            asymFixtures.Should().HaveCount(6);

            var convoyCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            var raiderCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (string b in bots3)
            {
                convoyCounts[b] = 0;
                raiderCounts[b] = 0;
            }
            foreach (MatchFixture fx in asymFixtures)
            {
                for (int s = 0; s < fx.Sides.Length; s++)
                {
                    if (fx.Sides[s].RoleId == "convoy") convoyCounts[fx.SideBotIds[s]]++;
                    else raiderCounts[fx.SideBotIds[s]]++;
                }
            }
            convoyCounts.Values.Should().OnlyContain(c => c == 4);
            raiderCounts.Values.Should().OnlyContain(c => c == 2);
        }

        [Test]
        public void S2_EscortRaid_LeagueId_AndSoloSideCount1NoStall()
        {
            var hc = HostDeterminismClass.Current();
            var soloRoster = VerseRosterSpec.Symmetric(1, 1, "pilot");
            var soloCfg = new VerseConfig("solo-stall", 1, "l-no-stall", "c1", "k1", hc, soloRoster, 0.5, 0.1);
            soloCfg.MaxTicks.Should().Be(5);

            var fixtures = TournamentScheduler.BuildSchedule(
                new[] { new ScenarioSeedSpec("nav", 1) },
                new[] { "p1" },
                soloRoster,
                mirrors: 4);
            fixtures.Should().HaveCount(1);

            var host = new PipelineTestHost(soloCfg, completeAtTick: 3);
            var brain = new TestBrain("p1", 0, (t, s) => new[] { (byte)t });
            MatchFixtureResult res = ValhallaMatchRunner.Run(host, fixtures[0], new[] { brain }, captureReplay: true);
            res.EndReason.Should().Be(MatchEndReason.Completed);
            res.SideResults.Should().HaveCount(1);
            res.SideResults[0].RoleId.Should().Be("pilot");
            res.Replay!.LeagueId.Should().Be("l-no-stall");
        }

        [Test]
        public void S4_TournamentRunner_ThreadInvariance_ForfeitSide_TimeoutPreserved_FaultSkip_AndDisposal()
        {
            var hc = HostDeterminismClass.Current();
            var roster = VerseRosterSpec.Symmetric(2, 1, "duelist");
            var cfg = new VerseConfig("duel", 2, "duelist", "code1", "cat1", hc, roster, 1.0, 0.1, cpuBudgetMs: 10.0, cpuPolicy: CpuBudgetPolicy.ForfeitSide, ontologyDigest: Sha("ont"));
            var seeds = Enumerable.Range(1, 6).Select(i => new ScenarioSeedSpec(i % 2 == 0 ? "sA" : "sB", i)).ToArray();
            var bots = new[] { "bot_a", "bot_b", "bot_c" };
            var meta = bots.ToDictionary(
                b => b,
                b => new BotEntryMeta("arch", "strat", SubmissionKind.BuiltIn, Sha(b)),
                StringComparer.Ordinal);
            var ts = new DateTimeOffset(2026, 12, 23, 1, 0, 0, TimeSpan.Zero);

            int disposedHostsSeq = 0;
            int disposedBrainsSeq = 0;
            BenchmarkRunResult seq = ValhallaTournamentRunner.Run(
                "run-seq",
                BenchmarkTrack.Eval,
                cfg,
                seeds,
                bots,
                meta,
                () => new PipelineTestHost(cfg, completeAtTick: 4, onDispose: () => Interlocked.Increment(ref disposedHostsSeq)),
                botId => new TestBrain(botId, 0, (t, s) => new[] { (byte)(botId[4] + t) }, () => Interlocked.Increment(ref disposedBrainsSeq)),
                ts,
                mirrors: 2,
                captureReplays: false,
                maxParallelism: 1);

            int disposedHostsPar = 0;
            int disposedBrainsPar = 0;
            BenchmarkRunResult par = ValhallaTournamentRunner.Run(
                "run-par",
                BenchmarkTrack.Eval,
                cfg,
                seeds,
                bots,
                meta,
                () => new PipelineTestHost(cfg, completeAtTick: 4, onDispose: () => Interlocked.Increment(ref disposedHostsPar)),
                botId => new TestBrain(botId, 0, (t, s) => new[] { (byte)(botId[4] + t) }, () => Interlocked.Increment(ref disposedBrainsPar)),
                ts,
                mirrors: 2,
                captureReplays: false,
                maxParallelism: 4);

            disposedHostsSeq.Should().Be(1);
            disposedBrainsSeq.Should().Be(seq.Fixtures.Count * 2);
            disposedHostsPar.Should().BeGreaterThanOrEqualTo(1);
            disposedBrainsPar.Should().Be(par.Fixtures.Count * 2);

            for (int i = 0; i < seq.Leaderboard.Count; i++)
            {
                seq.Leaderboard[i].BotId.Should().Be(par.Leaderboard[i].BotId);
                seq.Leaderboard[i].Mu.Should().Be(par.Leaderboard[i].Mu);
                seq.Leaderboard[i].Sigma.Should().Be(par.Leaderboard[i].Sigma);
                seq.Leaderboard[i].ConservativeScore.Should().Be(par.Leaderboard[i].ConservativeScore);
                seq.Leaderboard[i].Elo.Should().Be(par.Leaderboard[i].Elo);
            }

            // Missing metadata rejected
            Assert.Throws<KeyNotFoundException>(() => ValhallaTournamentRunner.Run(
                "bad", BenchmarkTrack.Quick, cfg, seeds, bots,
                new Dictionary<string, BotEntryMeta>(StringComparer.Ordinal) { ["bot_a"] = meta["bot_a"] },
                () => new PipelineTestHost(cfg, 2),
                id => new TestBrain(id, 0, (_, __) => Array.Empty<byte>()),
                ts));

            // Host Config mismatch in factory rejected & disposed
            int badHostDisposed = 0;
            var otherCfg = new VerseConfig("other", 1, "duelist", "code1", "cat1", hc, roster, 1.0, 0.1);
            Assert.Throws<InvalidOperationException>(() => ValhallaTournamentRunner.Run(
                "bad-host", BenchmarkTrack.Quick, cfg, seeds, bots, meta,
                () => new PipelineTestHost(otherCfg, 2, onDispose: () => Interlocked.Increment(ref badHostDisposed)),
                id => new TestBrain(id, 0, (_, __) => Array.Empty<byte>()),
                ts));
            badHostDisposed.Should().Be(1);

            // ForfeitSide: OnSideForfeited called ONCE, stops invoking runaway brain, preserves Timeout (not overwritten with Completed)
            var forfeitTimeoutCfg = new VerseConfig("duel", 1, "duelist", "c", "k", hc, roster, 0.5, 0.1, cpuBudgetMs: 2.0, cpuPolicy: CpuBudgetPolicy.ForfeitSide);
            var timeoutHost = new PipelineTestHost(forfeitTimeoutCfg, completeAtTick: 999);
            int runawayCalls = 0;
            var fixture = new MatchFixture(0, "s", 1, "", roster.Sides.ToArray(), new[] { "fast", "slow" });
            var brains = new[]
            {
                new TestBrain("fast", 0, (t, s) => new[] { (byte)t }),
                new TestBrain("slow", 0, (t, s) => { Interlocked.Increment(ref runawayCalls); Thread.Sleep(15); return new[] { (byte)t }; })
            };
            MatchFixtureResult forfeitTimeoutRes = ValhallaMatchRunner.Run(timeoutHost, fixture, brains, captureReplay: true);
            forfeitTimeoutRes.EndReason.Should().Be(MatchEndReason.Timeout);
            timeoutHost.ForfeitNotifications[1].Should().Be(1);
            runawayCalls.Should().Be(1);
            forfeitTimeoutRes.SideResults[0].Rank.Should().Be(1);
            forfeitTimeoutRes.SideResults[1].Disqualified.Should().BeTrue();
            forfeitTimeoutRes.SideResults[1].Rank.Should().Be(2);
            forfeitTimeoutRes.Replay!.SystemEvents.Should().Contain(e => e.EventKind == RecordedSystemEventKind.SideForfeited);

            // All-forfeited under ForfeitSide -> Disqualified with tied rank 1
            var allForfeitHost = new PipelineTestHost(forfeitTimeoutCfg, completeAtTick: 999);
            var bothSlow = new[]
            {
                new TestBrain("s0", 0, (t, s) => { Thread.Sleep(15); return new[] { (byte)t }; }),
                new TestBrain("s1", 0, (t, s) => { Thread.Sleep(15); return new[] { (byte)t }; })
            };
            MatchFixtureResult allForfeitRes = ValhallaMatchRunner.Run(allForfeitHost, fixture, bothSlow);
            allForfeitRes.EndReason.Should().Be(MatchEndReason.Disqualified);
            allForfeitRes.SideResults[0].Rank.Should().Be(1);
            allForfeitRes.SideResults[1].Rank.Should().Be(1);

            // Faulted & AbortMatch Disqualified skip OpenSkill
            var abortCfg = new VerseConfig("duel", 1, "duelist", "c", "k", hc, roster, 0.5, 0.1, cpuBudgetMs: 2.0, cpuPolicy: CpuBudgetPolicy.AbortMatch);
            var abortMeta = new Dictionary<string, BotEntryMeta>(StringComparer.Ordinal)
            {
                ["fast"] = new BotEntryMeta("a", "s", SubmissionKind.BuiltIn, Sha("fast")),
                ["slow"] = new BotEntryMeta("a", "s", SubmissionKind.BuiltIn, Sha("slow"))
            };
            BenchmarkRunResult abortRun = ValhallaTournamentRunner.Run(
                "abort-run", BenchmarkTrack.Eval, abortCfg, new[] { new ScenarioSeedSpec("s", 1) }, new[] { "fast", "slow" }, abortMeta,
                () => new PipelineTestHost(abortCfg, completeAtTick: 5),
                id => id == "slow"
                    ? new TestBrain(id, 0, (t, s) => { Thread.Sleep(15); return new[] { (byte)t }; })
                    : new TestBrain(id, 0, (t, s) => new[] { (byte)t }),
                ts, mirrors: 1);
            abortRun.Leaderboard.Should().OnlyContain(e => Math.Abs(e.Mu - 25.0) < 1e-12);
            abortRun.Leaderboard.First(e => e.BotId == "slow").Status.Should().Be(CompetitorStatus.DisqualifiedCpu);
        }

        [Test]
        public void S4_PromotionGate_EnforcesAllFailClosedGuards()
        {
            var hc = HostDeterminismClass.Current();
            var roster = VerseRosterSpec.Asymmetric(new SideSpec("convoy", 1), new SideSpec("raider", 1));
            var cfg = new VerseConfig("escort", 2, "escort", "code2", "cat2", hc, roster, 1.0, 0.1, cpuBudgetMs: 10.0, cpuPolicy: CpuBudgetPolicy.ForfeitSide, ontologyDigest: Sha("ont2"));
            var seeds = new[] { new ScenarioSeedSpec("s1", 1), new ScenarioSeedSpec("s2", 2) };
            var bots = new[] { "inc", "cand" };
            var meta = new Dictionary<string, BotEntryMeta>(StringComparer.Ordinal)
            {
                ["inc"] = new BotEntryMeta("dsl", "escort", SubmissionKind.PolicyDsl, Sha("inc")),
                ["cand"] = new BotEntryMeta("dsl", "escort", SubmissionKind.PolicyDsl, Sha("cand"))
            };
            var ts = new DateTimeOffset(2026, 12, 23, 2, 0, 0, TimeSpan.Zero);

            BenchmarkRunResult evalRun = ValhallaTournamentRunner.Run(
                "eval-1", BenchmarkTrack.Eval, cfg, seeds, bots, meta,
                () => new PipelineTestHost(cfg, completeAtTick: 3, winnerBotId: "cand"),
                id => new TestBrain(id, 0, (t, s) => new[] { (byte)t }),
                ts, mirrors: 2);

            var unratedSeed = new ChampionSlot(
                "escort", "escort", "dsl", "escort", "inc", hc,
                verseRev: 1, codeRev: "code1", catalogRev: "cat1", ontologyDigest: Sha("ont1"),
                sourceSha256: Sha("inc"), promotedUtc: ts, evalRunId: "",
                conservativeScore: 0.0, elo: 1200.0, mu: 25.0, sigma: 25.0 / 3.0);

            // Bootstrapping against unrated seed skips rev/digest, passes HostClass
            PromotionGate.Evaluate(evalRun, "cand", unratedSeed, minLift: 0.0, minMatches: 2, minMatchesPerRole: 2, allowBaselineBootstrap: true)
                .Accepted.Should().BeTrue();

            // Without allowBaselineBootstrap, rev/digest mismatch fails
            PromotionGate.Evaluate(evalRun, "cand", unratedSeed, allowBaselineBootstrap: false)
                .Accepted.Should().BeFalse();

            // HostClass mismatch NEVER bypassed even with allowBaselineBootstrap=true
            var wrongHostSeed = new ChampionSlot(
                "escort", "escort", "dsl", "escort", "inc", HostDeterminismClass.Parse("net10-linux-arm64"),
                1, "code1", "cat1", Sha("ont1"), Sha("inc"), ts, "", 0.0, 1200.0, 25.0, 25.0 / 3.0);
            PromotionGate.Evaluate(evalRun, "cand", wrongHostSeed, allowBaselineBootstrap: true)
                .Accepted.Should().BeFalse();

            // Matching rated incumbent
            var matchingInc = new ChampionSlot(
                "escort", "escort", "dsl", "escort", "inc", hc,
                2, "code2", "cat2", Sha("ont2"), Sha("inc"), ts, "prev-eval", 0.0, 1200.0, 25.0, 25.0 / 3.0,
                new[] { new ChampionHistoryEntry(1, ts, null, "inc", "prev-eval", Sha("inc"), 0.0, 1200.0, 25.0, 25.0 / 3.0) });

            // Self-promotion rejected
            PromotionGate.Evaluate(evalRun, "inc", matchingInc).Accepted.Should().BeFalse();

            // Tampered LeaderboardEntry counts rejected (fail-closed cross-check)
            var tamperedLb = evalRun.Leaderboard.Select(e =>
                e.BotId == "cand"
                    ? new LeaderboardEntry(e.BotId, e.ArchitectureId, e.StrategyId, e.SourceKind, e.SourceSha256,
                        e.Status, e.Matches + 10, e.Wins, e.Losses, e.Draws, e.Disqualified, e.Faulted, e.DecisionCalls,
                        e.AvgCpuMs, e.MaxCpuMs, e.ConservativeScore, e.Elo, e.Mu, e.Sigma, e.RoleCounts, e.Metrics)
                    : e).ToArray();
            var tamperedRun = new BenchmarkRunResult(evalRun.Metadata, tamperedLb, evalRun.Fixtures, evalRun.SubmissionHashesByBotId, evalRun.Warnings);
            PromotionGate.Evaluate(tamperedRun, "cand", matchingInc).Accepted.Should().BeFalse();

            // Duplicate BotId in leaderboard rejected
            var dupLbRun = new BenchmarkRunResult(evalRun.Metadata, new[] { evalRun.Leaderboard[0], evalRun.Leaderboard[0] },
                evalRun.Fixtures, evalRun.SubmissionHashesByBotId, evalRun.Warnings);
            PromotionGate.Evaluate(dupLbRun, "cand", matchingInc).Accepted.Should().BeFalse();

            // Unhealthy incumbent (Status != Ok) rejected
            var unhealthyIncLb = evalRun.Leaderboard.Select(e =>
                e.BotId == "inc"
                    ? new LeaderboardEntry(e.BotId, e.ArchitectureId, e.StrategyId, e.SourceKind, e.SourceSha256,
                        CompetitorStatus.CpuBudgetExceeded, e.Matches, e.Wins, e.Losses, e.Draws, e.Disqualified, e.Faulted, e.DecisionCalls,
                        e.AvgCpuMs, e.MaxCpuMs, e.ConservativeScore, e.Elo, e.Mu, e.Sigma, e.RoleCounts, e.Metrics)
                    : e).ToArray();
            var unhealthyIncRun = new BenchmarkRunResult(evalRun.Metadata, unhealthyIncLb, evalRun.Fixtures, evalRun.SubmissionHashesByBotId, evalRun.Warnings);
            PromotionGate.Evaluate(unhealthyIncRun, "cand", matchingInc).Accepted.Should().BeFalse();

            // Incumbent hash mismatch vs SubmissionHashesByBotId rejected
            var wrongIncHash = new Dictionary<string, string>(evalRun.SubmissionHashesByBotId, StringComparer.Ordinal) { ["inc"] = Sha("wrong") };
            PromotionGate.Evaluate(new BenchmarkRunResult(evalRun.Metadata, evalRun.Leaderboard, evalRun.Fixtures, wrongIncHash, evalRun.Warnings), "cand", matchingInc)
                .Accepted.Should().BeFalse();

            // Role floor enforced on asymmetric roster
            PromotionGate.Evaluate(evalRun, "cand", matchingInc, minMatchesPerRole: 99, allowBaselineBootstrap: false)
                .Accepted.Should().BeFalse();

            // Empty requiredScenarioIds checks all distinct scenarios (fails if any scenario has completion < minCompletionRate)
            var timeoutFixtures = evalRun.Fixtures.Select(f =>
                f.Fixture.ScenarioId == "s2"
                    ? new MatchFixtureResult(f.Fixture, MatchEndReason.Timeout, f.SimTime, f.TickCount, f.FinalDigest, null, f.SideResults, null)
                    : f).ToArray();
            var partialTimeoutRun = new BenchmarkRunResult(evalRun.Metadata, evalRun.Leaderboard, timeoutFixtures, evalRun.SubmissionHashesByBotId, evalRun.Warnings);
            PromotionGate.Evaluate(partialTimeoutRun, "cand", matchingInc, minCompletionRate: 0.8, requiredScenarioIds: Array.Empty<string>())
                .Accepted.Should().BeFalse();

            // Advisory CpuPolicy rejected
            var advMeta = new BenchmarkRunMetadata("r", ts, BenchmarkTrack.Eval, cfg.VerseId, cfg.LeagueId, cfg.Revision, cfg.CodeRev, cfg.CatalogRev,
                cfg.OntologyDigest, hc, cfg.CpuBudgetMs, CpuBudgetPolicy.Advisory, cfg.Roster, null, evalRun.Fixtures.Count, 2, 2);
            PromotionGate.Evaluate(new BenchmarkRunResult(advMeta, evalRun.Leaderboard, evalRun.Fixtures, evalRun.SubmissionHashesByBotId, evalRun.Warnings), "cand", matchingInc)
                .Accepted.Should().BeFalse();

            // Undefined CpuBudgetPolicy and non-positive CpuBudgetMs rejected
            Assert.Throws<ArgumentOutOfRangeException>(() => new BenchmarkRunMetadata(
                "r-bad-pol", ts, BenchmarkTrack.Eval, cfg.VerseId, cfg.LeagueId, cfg.Revision, cfg.CodeRev, cfg.CatalogRev,
                cfg.OntologyDigest, hc, 10.0, (CpuBudgetPolicy)99, cfg.Roster, null, evalRun.Fixtures.Count, 2, 2));
            Assert.Throws<ArgumentOutOfRangeException>(() => new BenchmarkRunMetadata(
                "r-bad-ms", ts, BenchmarkTrack.Eval, cfg.VerseId, cfg.LeagueId, cfg.Revision, cfg.CodeRev, cfg.CatalogRev,
                cfg.OntologyDigest, hc, double.NaN, CpuBudgetPolicy.ForfeitSide, cfg.Roster, null, evalRun.Fixtures.Count, 2, 2));

            var zeroBudgetMeta = new BenchmarkRunMetadata("r-zero", ts, BenchmarkTrack.Eval, cfg.VerseId, cfg.LeagueId, cfg.Revision, cfg.CodeRev, cfg.CatalogRev,
                cfg.OntologyDigest, hc, 0.0, CpuBudgetPolicy.ForfeitSide, cfg.Roster, null, evalRun.Fixtures.Count, 2, 2);
            PromotionGate.Evaluate(new BenchmarkRunResult(zeroBudgetMeta, evalRun.Leaderboard, evalRun.Fixtures, evalRun.SubmissionHashesByBotId, evalRun.Warnings), "cand", matchingInc)
                .Accepted.Should().BeFalse();

            // Non-finite Mu or Sigma rejected even when ConservativeScore is finite
            var nanCandLb = evalRun.Leaderboard.Select(e =>
                e.BotId == "cand"
                    ? new LeaderboardEntry(e.BotId, e.ArchitectureId, e.StrategyId, e.SourceKind, e.SourceSha256,
                        e.Status, e.Matches, e.Wins, e.Losses, e.Draws, e.Disqualified, e.Faulted, e.DecisionCalls,
                        e.AvgCpuMs, e.MaxCpuMs, 99.0, e.Elo, double.NaN, double.NaN, e.RoleCounts, e.Metrics)
                    : e).ToArray();
            PromotionGate.Evaluate(new BenchmarkRunResult(evalRun.Metadata, nanCandLb, evalRun.Fixtures, evalRun.SubmissionHashesByBotId, evalRun.Warnings), "cand", matchingInc)
                .Accepted.Should().BeFalse();

            var nanIncLb = evalRun.Leaderboard.Select(e =>
                e.BotId == "inc"
                    ? new LeaderboardEntry(e.BotId, e.ArchitectureId, e.StrategyId, e.SourceKind, e.SourceSha256,
                        e.Status, e.Matches, e.Wins, e.Losses, e.Draws, e.Disqualified, e.Faulted, e.DecisionCalls,
                        e.AvgCpuMs, e.MaxCpuMs, 0.0, e.Elo, double.NaN, double.PositiveInfinity, e.RoleCounts, e.Metrics)
                    : e).ToArray();
            PromotionGate.Evaluate(new BenchmarkRunResult(evalRun.Metadata, nanIncLb, evalRun.Fixtures, evalRun.SubmissionHashesByBotId, evalRun.Warnings), "cand", matchingInc)
                .Accepted.Should().BeFalse();

            // ValhallaMatchRunner.Run rejects role-swapped fixture.Sides against host.Config.Roster
            var swappedFixture = new MatchFixture(0, "s1", 1, "", new[] { new SideSpec("raider", 1), new SideSpec("convoy", 1) }, new[] { "inc", "cand" });
            var asymBrains = new[]
            {
                new TestBrain("inc", 0, (t, s) => new[] { (byte)t }),
                new TestBrain("cand", 0, (t, s) => new[] { (byte)t })
            };
            Assert.Throws<ArgumentException>(() => ValhallaMatchRunner.Run(new PipelineTestHost(cfg, completeAtTick: 3), swappedFixture, asymBrains));
        }

        [Test]
        public void S7_And_S8_DrainOnNoReplay_MaxTicks_NanJsonNull_TeamPerformanceEquals_AndShortHashCard()
        {
            var hc = HostDeterminismClass.Current();
            var roster = VerseRosterSpec.Symmetric(2);
            // 1.0 / 0.1 without -1e-9 would round up to 11; MaxTicks must be exactly 10
            var cfg = new VerseConfig("v", 1, "duelist", "c", "k", hc, roster, 1.0, 0.1);
            cfg.MaxTicks.Should().Be(10);

            var fixture = new MatchFixture(0, "s", 1, "", roster.Sides.ToArray(), new[] { "a", "b" });
            var host = new PipelineTestHost(cfg, completeAtTick: 3);
            var brains = new[]
            {
                new TestBrain("a", 0, (t, s) => new[] { (byte)t }),
                new TestBrain("b", 0, (t, s) => new[] { (byte)t })
            };

            // captureReplay=false still drains commands and events every tick
            MatchFixtureResult noRep = ValhallaMatchRunner.Run(host, fixture, brains, captureReplay: false);
            noRep.Replay.Should().BeNull();
            host.DrainRecordedCommands().Should().BeEmpty();
            host.DrainSystemEvents().Should().BeEmpty();

            // TeamPerformance.Equals element-by-element
            var tp1 = new TeamPerformance(1, new[] { "a", "b" });
            var tp2 = new TeamPerformance(1, new[] { "a", "b" });
            var tp3 = new TeamPerformance(1, new[] { "a", "c" });
            tp1.Equals(tp2).Should().BeTrue();
            tp1.GetHashCode().Should().Be(tp2.GetHashCode());
            tp1.Equals(tp3).Should().BeFalse();

            // NaN / Infinity metrics -> null in JSON/NDJSON and '-' in Markdown + Ordinal sorted
            var ts = new DateTimeOffset(2026, 12, 23, 3, 0, 0, TimeSpan.Zero);
            var nanMetrics = new Dictionary<string, double>(StringComparer.Ordinal)
            {
                ["zeta"] = double.PositiveInfinity,
                ["alpha"] = double.NaN,
                ["beta"] = 1.5
            };
            var lb = new[]
            {
                new LeaderboardEntry("a", "arch", "strat", SubmissionKind.BuiltIn, Sha("a"), CompetitorStatus.Ok,
                    1, 1, 0, 0, 0, 0, 3, 0.1, 0.2, 5.0, 1200.0, 25.0, 8.0,
                    new Dictionary<string, int>(StringComparer.Ordinal) { ["contender"] = 1 }, nanMetrics)
            };
            var sideRes = new[]
            {
                new SideMatchResult(0, "contender", 1, "a", 1, false, false, null, 100, 3, 0.2, nanMetrics),
                new SideMatchResult(1, "contender", 1, "b", 2, false, false, null, 100, 3, 0.2, nanMetrics)
            };
            var runRes = new BenchmarkRunResult(
                new BenchmarkRunMetadata("run-nan", ts, BenchmarkTrack.Dev, "v", "duelist", 1, "c", "k", "", hc, 0.0, CpuBudgetPolicy.Advisory, roster, null, 1, 1, 1),
                lb,
                new[] { new MatchFixtureResult(fixture, MatchEndReason.Completed, 0.3, 3, 123UL, null, sideRes, null) },
                new Dictionary<string, string>(StringComparer.Ordinal) { ["a"] = Sha("a"), ["b"] = Sha("b") },
                Array.Empty<string>());

            string json = BenchmarkReportWriter.FormatJson(runRes);
            using (JsonDocument doc = JsonDocument.Parse(json))
            {
                JsonElement metricsEl = doc.RootElement.GetProperty("leaderboard")[0].GetProperty("metrics");
                metricsEl.GetProperty("alpha").ValueKind.Should().Be(JsonValueKind.Null);
                metricsEl.GetProperty("zeta").ValueKind.Should().Be(JsonValueKind.Null);
                metricsEl.GetProperty("beta").GetDouble().Should().Be(1.5);
                metricsEl.EnumerateObject().Select(p => p.Name).Should().Equal("alpha", "beta", "zeta");
            }

            string ndjson = BenchmarkReportWriter.FormatTelemetryNdjson(runRes);
            ndjson.Trim().Split('\n').Should().HaveCount(2);

            string md = BenchmarkReportWriter.FormatMarkdown(runRes);
            md.Should().Contain("alpha=-, beta=1.5, zeta=-");

            // Submission card short-hash guard
            var card = new BenchmarkSubmissionReport(
                "sub-1", "run-nan", ts, BenchmarkTrack.Eval, "v", "duelist", hc, "a", null,
                Sha("a"), null, new PromotionVerdict(true, Array.Empty<string>(), 1.0, lb[0], null, "a", null), "");
            BenchmarkReportWriter.FormatSubmissionCardMarkdown(card).Should().Contain("ACCEPTED");
        }

        private sealed class TestBrain : IDisposable
        {
            private readonly Action? _onDispose;
            private readonly Func<long, int, byte[]> _fn;
            public string BotId { get; }
            public TestBrain(string botId, int _, Func<long, int, byte[]> fn, Action? onDispose = null)
            {
                BotId = botId;
                _fn = fn;
                _onDispose = onDispose;
            }
            public byte[] Decide(long tick, int side) => _fn(tick, side);
            public void Dispose() => _onDispose?.Invoke();
        }

        private sealed class PipelineTestHost : IVerseHost<TestBrain>, IDisposable
        {
            private readonly int _completeAtTick;
            private readonly string? _winnerBotId;
            private readonly Action? _onDispose;
            private MatchFixture _fixture = default!;
            private IReadOnlyList<TestBrain> _brains = Array.Empty<TestBrain>();
            private readonly List<RecordedSideCommand> _cmds = new List<RecordedSideCommand>();
            private readonly List<RecordedSystemEvent> _events = new List<RecordedSystemEvent>();
            private bool[] _forfeited = Array.Empty<bool>();
            public int[] ForfeitNotifications { get; private set; } = Array.Empty<int>();
            private ulong _digest;
            private long _tick;
            private double _simTime;

            public PipelineTestHost(VerseConfig config, int completeAtTick, string? winnerBotId = null, Action? onDispose = null)
            {
                Config = config;
                _completeAtTick = completeAtTick;
                _winnerBotId = winnerBotId;
                _onDispose = onDispose;
            }

            public VerseConfig Config { get; }
            public bool IsCompleted => _tick >= _completeAtTick;
            public double SimTime => _simTime;
            public long TickCount => _tick;

            public void InitializeForFixture(MatchFixture fixture, IReadOnlyList<TestBrain> sideBrains)
            {
                _fixture = fixture;
                _brains = sideBrains;
                _tick = 0;
                _simTime = 0.0;
                _digest = (ulong)(uint)fixture.Seed ^ 0x9E3779B97F4A7C15UL;
                _cmds.Clear();
                _events.Clear();
                _forfeited = new bool[sideBrains.Count];
                ForfeitNotifications = new int[sideBrains.Count];
            }

            public void Step(double fixedDt, SlotDecisionMeter? decisionMeter = null)
            {
                _tick++;
                _simTime += fixedDt;
                _cmds.Clear();
                _events.Clear();

                for (int side = 0; side < _brains.Count; side++)
                {
                    if (_forfeited[side]) continue;
                    int captured = side;
                    byte[] payload = decisionMeter != null
                        ? decisionMeter.Measure(side, () => _brains[captured].Decide(_tick, captured))
                        : _brains[side].Decide(_tick, side);
                    _cmds.Add(new RecordedSideCommand(side, payload));
                    unchecked
                    {
                        for (int i = 0; i < payload.Length; i++)
                        {
                            _digest = (_digest * 1099511628211UL) ^ payload[i];
                        }
                    }
                }
            }

            public void OnSideForfeited(int sideId)
            {
                _forfeited[sideId] = true;
                ForfeitNotifications[sideId]++;
                _events.Add(new RecordedSystemEvent(_tick, RecordedSystemEventKind.SideForfeited, new[] { (byte)sideId }));
            }

            public IReadOnlyList<int> GetPlacements()
            {
                var ranks = new int[_fixture.SideBotIds.Length];
                for (int i = 0; i < ranks.Length; i++)
                {
                    if (_winnerBotId != null)
                    {
                        ranks[i] = _fixture.SideBotIds[i] == _winnerBotId ? 1 : 2;
                    }
                    else
                    {
                        ranks[i] = i + 1;
                    }
                }
                return ranks;
            }

            public ulong ComputeStateDigest() => _digest;
            public IReadOnlyDictionary<string, double> ReadMetrics(int sideId)
                => new Dictionary<string, double>(StringComparer.Ordinal) { ["score"] = _tick + sideId };
            public IReadOnlyList<RecordedSideCommand> DrainRecordedCommands()
            {
                var arr = _cmds.ToArray();
                _cmds.Clear();
                return arr;
            }
            public IReadOnlyList<RecordedSystemEvent> DrainSystemEvents()
            {
                var arr = _events.ToArray();
                _events.Clear();
                return arr;
            }
            public void Dispose() => _onDispose?.Invoke();
        }
    }
}
