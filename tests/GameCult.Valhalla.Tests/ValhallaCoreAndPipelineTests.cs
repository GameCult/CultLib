using System;
using System.Collections.Generic;
using System.Diagnostics;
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
            forfeitTimeoutRes.HasCpuForfeit.Should().BeTrue();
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
                ["inc"] = new BotEntryMeta("dsl", "escort", SubmissionKind.PolicyDsl, Sha("inc"), Sha("ont2")),
                ["cand"] = new BotEntryMeta("dsl", "escort", SubmissionKind.PolicyDsl, Sha("cand"), Sha("ont2"))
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

        [Test]
        public void Wave1C_ForfeitSideNoOpenSkillPollution_FaultIsolation_StallGuard_Cancellation_AndWarmup()
        {
            var hc = HostDeterminismClass.Current();
            var roster = VerseRosterSpec.Symmetric(2, 1, "duelist");
            var ts = new DateTimeOffset(2026, 12, 23, 9, 0, 0, TimeSpan.Zero);

            // 1. ForfeitSide does NOT pollute OpenSkill ratings even when match finishes Completed/Timeout
            var forfeitCfg = new VerseConfig("duel", 1, "duelist", "c", "k", hc, roster, 0.5, 0.1, cpuBudgetMs: 2.0, cpuPolicy: CpuBudgetPolicy.ForfeitSide);
            var forfeitMeta = new Dictionary<string, BotEntryMeta>(StringComparer.Ordinal)
            {
                ["fast"] = new BotEntryMeta("a", "s", SubmissionKind.BuiltIn, Sha("fast")),
                ["slow"] = new BotEntryMeta("a", "s", SubmissionKind.BuiltIn, Sha("slow"))
            };
            BenchmarkRunResult forfeitRun = ValhallaTournamentRunner.Run(
                "forfeit-noskill",
                BenchmarkTrack.Eval,
                forfeitCfg,
                new[] { new ScenarioSeedSpec("s1", 1) },
                new[] { "fast", "slow" },
                forfeitMeta,
                () => new PipelineTestHost(forfeitCfg, completeAtTick: 3),
                id => id == "slow"
                    ? new TestBrain(id, 0, (t, s) => { Thread.Sleep(15); return new[] { (byte)t }; })
                    : new TestBrain(id, 0, (t, s) => new[] { (byte)t }),
                ts,
                mirrors: 5);

            forfeitRun.Metadata.Mirrors.Should().Be(2); // clamped from 5 to SideCount=2
            forfeitRun.Fixtures.Should().OnlyContain(f => f.HasCpuForfeit);
            forfeitRun.Leaderboard.Should().OnlyContain(e => Math.Abs(e.Mu - 25.0) < 1e-12 && e.Wins == 0 && e.Losses == 0);
            forfeitRun.Leaderboard.First(e => e.BotId == "slow").Status.Should().Be(CompetitorStatus.DisqualifiedCpu);
            forfeitRun.Leaderboard.First(e => e.BotId == "slow").Disqualified.Should().Be(2);
            PromotionGate.Evaluate(forfeitRun, "slow").Accepted.Should().BeFalse();

            // 2. Per-fixture fault isolation: InitializeForFixture throw, brainFactory throw, GetPlacements throw, Dispose throw
            var normalCfg = new VerseConfig("duel", 1, "duelist", "c", "k", hc, roster, 0.5, 0.1);
            var bots3 = new[] { "ok_a", "bad_factory", "bad_dispose" };
            var meta3 = bots3.ToDictionary(b => b, b => new BotEntryMeta("a", "s", SubmissionKind.BuiltIn, Sha(b)), StringComparer.Ordinal);
            var seeds3 = new[]
            {
                new ScenarioSeedSpec("ok", 1),
                new ScenarioSeedSpec("init_fail", 2),
                new ScenarioSeedSpec("place_fail", 3)
            };

            BenchmarkRunResult isolatedRun = ValhallaTournamentRunner.Run(
                "fault-iso",
                BenchmarkTrack.Dev,
                normalCfg,
                seeds3,
                bots3,
                meta3,
                () => new FaultInjectingHost(normalCfg),
                id =>
                {
                    if (id == "bad_factory") throw new InvalidOperationException("brainFactory boom");
                    if (id == "bad_dispose") return new TestBrain(id, 0, (t, s) => new[] { (byte)t }, () => throw new InvalidOperationException("dispose boom"));
                    return new TestBrain(id, 0, (t, s) => new[] { (byte)t });
                },
                ts,
                mirrors: 2,
                maxParallelism: 2);

            isolatedRun.Fixtures.Should().HaveCount(6);
            isolatedRun.Fixtures.Should().OnlyContain(f => f.EndReason == MatchEndReason.Faulted);

            // Dedicated 2-bot Dispose isolation: throwing brain[0].Dispose() still disposes brain[1] and maintains Replay.EndReason consistency
            int okBDisposedCount = 0;
            var disposePair = new[] { "bad_dispose", "ok_b" };
            var disposeMeta = disposePair.ToDictionary(b => b, b => new BotEntryMeta("a", "s", SubmissionKind.BuiltIn, Sha(b)), StringComparer.Ordinal);
            BenchmarkRunResult disposeRun = ValhallaTournamentRunner.Run(
                "dispose-iso",
                BenchmarkTrack.Dev,
                normalCfg,
                new[] { new ScenarioSeedSpec("ok", 1) },
                disposePair,
                disposeMeta,
                () => new FaultInjectingHost(normalCfg),
                id => id == "bad_dispose"
                    ? new TestBrain(id, 0, (t, s) => new[] { (byte)t }, () => throw new InvalidOperationException("dispose boom"))
                    : new TestBrain(id, 0, (t, s) => new[] { (byte)t }, () => Interlocked.Increment(ref okBDisposedCount)),
                ts,
                mirrors: 2,
                captureReplays: true);
            disposeRun.Fixtures.Should().HaveCount(2);
            okBDisposedCount.Should().Be(2);
            disposeRun.Fixtures.Should().OnlyContain(f => f.EndReason == MatchEndReason.Faulted && f.Replay != null && f.Replay.EndReason == MatchEndReason.Faulted);

            using (var cancelWithThrowDisposeCts = new CancellationTokenSource())
            {
                int okBDisposedOnCancel = 0;
                Assert.Throws<OperationCanceledException>(() => ValhallaTournamentRunner.Run(
                    "dispose-cancel",
                    BenchmarkTrack.Dev,
                    normalCfg,
                    new[] { new ScenarioSeedSpec("ok", 1) },
                    disposePair,
                    disposeMeta,
                    () => new FaultInjectingHost(normalCfg),
                    id => id == "bad_dispose"
                        ? new TestBrain(id, 0, (t, s) => { cancelWithThrowDisposeCts.Cancel(); return new[] { (byte)t }; }, () => throw new InvalidOperationException("dispose boom"))
                        : new TestBrain(id, 0, (t, s) => new[] { (byte)t }, () => Interlocked.Increment(ref okBDisposedOnCancel)),
                    ts,
                    mirrors: 1,
                    cancellationToken: cancelWithThrowDisposeCts.Token));
                okBDisposedOnCancel.Should().Be(1);
            }

            // 3. Host stall guard: Step fails to advance TickCount while !IsCompleted
            var stallHost = new StallHost(normalCfg);
            var stallFixture = new MatchFixture(0, "s1", 1, "", roster.Sides.ToArray(), new[] { "a", "b" });
            var pairBrains = new[]
            {
                new TestBrain("a", 0, (t, s) => new[] { (byte)t }),
                new TestBrain("b", 0, (t, s) => new[] { (byte)t })
            };
            MatchFixtureResult stallRes = ValhallaMatchRunner.Run(stallHost, stallFixture, pairBrains);
            stallRes.EndReason.Should().Be(MatchEndReason.Faulted);
            stallRes.FaultMessage.Should().Contain("stalled");

            // 4. CancellationToken across MatchRunner, TournamentRunner (seq & par), and ReplayVerifier
            using (var cts = new CancellationTokenSource())
            {
                var cancelBrains = new[]
                {
                    new TestBrain("a", 0, (t, s) => { if (t == 2) cts.Cancel(); return new[] { (byte)t }; }),
                    new TestBrain("b", 0, (t, s) => new[] { (byte)t })
                };
                Assert.Throws<OperationCanceledException>(() =>
                    ValhallaMatchRunner.Run(new PipelineTestHost(normalCfg, completeAtTick: 5), stallFixture, cancelBrains, cancellationToken: cts.Token));
            }
            using (var preCanceled = new CancellationTokenSource())
            {
                preCanceled.Cancel();
                Assert.Throws<OperationCanceledException>(() =>
                    ValhallaTournamentRunner.Run("c1", BenchmarkTrack.Quick, normalCfg, new[] { new ScenarioSeedSpec("s", 1) },
                        new[] { "fast", "slow" }, forfeitMeta, () => new PipelineTestHost(normalCfg, 2),
                        id => new TestBrain(id, 0, (t, s) => new[] { (byte)t }), ts, maxParallelism: 1, cancellationToken: preCanceled.Token));
                Assert.Throws<OperationCanceledException>(() =>
                    ValhallaTournamentRunner.Run("c2", BenchmarkTrack.Quick, normalCfg, new[] { new ScenarioSeedSpec("s", 1), new ScenarioSeedSpec("s", 2) },
                        new[] { "fast", "slow" }, forfeitMeta, () => new PipelineTestHost(normalCfg, 2),
                        id => new TestBrain(id, 0, (t, s) => new[] { (byte)t }), ts, maxParallelism: 2, cancellationToken: preCanceled.Token));

                ValhallaReplayEnvelope sampleEnv = ValhallaMatchRunner.Run(new PipelineTestHost(normalCfg, 2), stallFixture, pairBrains, captureReplay: true).Replay!;
                Assert.Throws<OperationCanceledException>(() =>
                    ValhallaReplayVerifier.Verify(sampleEnv, new PipelineTestHost(normalCfg, 2), stallFixture, pairBrains, cancellationToken: preCanceled.Token));
            }

            // 5. SlotDecisionMeter WarmupCalls and ConsecutiveViolationsToForfeit
            var meter = new SlotDecisionMeter(2, cpuBudgetMs: 2.0, CpuBudgetPolicy.ForfeitSide, warmupCalls: 2, consecutiveViolationsToForfeit: 2);
            meter.Measure(0, () => { Thread.Sleep(10); return 1; }); // warmup 1
            meter.Measure(0, () => { Thread.Sleep(10); return 2; }); // warmup 2
            meter.IsDisqualified(0).Should().BeFalse();
            meter.Measure(0, () => { Thread.Sleep(10); return 3; }); // post-warmup violation 1
            meter.IsDisqualified(0).Should().BeFalse();
            meter.GetConsecutiveViolations(0).Should().Be(1);
            meter.Measure(0, () => 4); // fast call resets streak
            meter.GetConsecutiveViolations(0).Should().Be(0);
            meter.Measure(0, () => { Thread.Sleep(10); return 5; }); // post-warmup violation 1
            meter.IsDisqualified(0).Should().BeFalse();
            meter.Measure(0, () => { Thread.Sleep(10); return 6; }); // post-warmup violation 2 -> forfeit
            meter.IsDisqualified(0).Should().BeTrue();
        }

        [Test]
        public void Wave1C_SchedulerOrderInvariance_PromotionGateTightening_AndReportWriterHardening()
        {
            var hc = HostDeterminismClass.Current();
            var roster = VerseRosterSpec.Symmetric(2, 1, "contender");
            var seeds = new[]
            {
                new ScenarioSeedSpec("s1", 10),
                new ScenarioSeedSpec("s2", 20),
                new ScenarioSeedSpec("s1", 30),
                new ScenarioSeedSpec("s2", 40)
            };

            // 1. TournamentScheduler order invariance
            IReadOnlyList<MatchFixture> schedA = TournamentScheduler.BuildSchedule(seeds, new[] { "alpha", "beta", "gamma", "delta" }, roster, mirrors: 2);
            IReadOnlyList<MatchFixture> schedB = TournamentScheduler.BuildSchedule(seeds, new[] { "gamma", "alpha", "delta", "beta" }, roster, mirrors: 2);
            schedA.Should().HaveCount(schedB.Count);
            for (int i = 0; i < schedA.Count; i++)
            {
                schedA[i].FixtureIndex.Should().Be(schedB[i].FixtureIndex);
                schedA[i].ScenarioId.Should().Be(schedB[i].ScenarioId);
                schedA[i].Seed.Should().Be(schedB[i].Seed);
                schedA[i].SideBotIds.Should().Equal(schedB[i].SideBotIds);
            }

            // 2. PromotionGate tightened checks
            var cfg = new VerseConfig("v1", 1, "l1", "c1", "k1", hc, roster, 1.0, 0.1, cpuBudgetMs: 10.0, cpuPolicy: CpuBudgetPolicy.ForfeitSide, ontologyDigest: Sha("ont"));
            var ts = new DateTimeOffset(2026, 12, 23, 10, 0, 0, TimeSpan.Zero);
            var bots = new[] { "inc", "cand", "unrelated1", "unrelated2" };
            var meta = new Dictionary<string, BotEntryMeta>(StringComparer.Ordinal)
            {
                ["inc"] = new BotEntryMeta("dsl", "s", SubmissionKind.PolicyDsl, Sha("inc"), Sha("ont")),
                ["cand"] = new BotEntryMeta("dsl", "s", SubmissionKind.PolicyDsl, Sha("cand"), Sha("ont")),
                ["unrelated1"] = new BotEntryMeta("b", "s", SubmissionKind.BuiltIn, Sha("unrelated1")),
                ["unrelated2"] = new BotEntryMeta("b", "s", SubmissionKind.BuiltIn, Sha("unrelated2"))
            };
            BenchmarkRunResult baseRun = ValhallaTournamentRunner.Run(
                "gate-base",
                BenchmarkTrack.Eval,
                cfg,
                seeds,
                bots,
                meta,
                () => new PipelineTestHost(cfg, 3, winnerBotId: "cand"),
                id => new TestBrain(id, 0, (t, s) => new[] { (byte)t }),
                ts,
                mirrors: 2);
            var incumbentSlot = new ChampionSlot("v1", "l1", "dsl", "s", "inc", hc, 1, "c1", "k1", Sha("ont"), Sha("inc"), ts, "prev", 0.0, 1200.0, 25.0, 25.0 / 3.0,
                new[] { new ChampionHistoryEntry(1, ts, null, "inc", "prev", Sha("inc"), 0.0, 1200.0, 25.0, 25.0 / 3.0) });

            // Sigma <= 0 rejected
            var zeroSigmaLb = baseRun.Leaderboard.Select(e => e.BotId == "cand"
                ? new LeaderboardEntry(e.BotId, e.ArchitectureId, e.StrategyId, e.SourceKind, e.SourceSha256,
                    e.Status, e.Matches, e.Wins, e.Losses, e.Draws, e.Disqualified, e.Faulted, e.DecisionCalls,
                    e.AvgCpuMs, e.MaxCpuMs, e.Mu, e.Elo, e.Mu, 0.0, e.RoleCounts, e.Metrics)
                : e).ToArray();
            PromotionGate.Evaluate(new BenchmarkRunResult(baseRun.Metadata, zeroSigmaLb, baseRun.Fixtures, baseRun.SubmissionHashesByBotId, baseRun.Warnings), "cand", incumbentSlot)
                .Accepted.Should().BeFalse();

            // Tampered ConservativeScore != Mu - 3 * Sigma rejected
            var tamperedScoreLb = baseRun.Leaderboard.Select(e => e.BotId == "cand"
                ? new LeaderboardEntry(e.BotId, e.ArchitectureId, e.StrategyId, e.SourceKind, e.SourceSha256,
                    e.Status, e.Matches, e.Wins, e.Losses, e.Draws, e.Disqualified, e.Faulted, e.DecisionCalls,
                    e.AvgCpuMs, e.MaxCpuMs, e.ConservativeScore + 1.0, e.Elo, e.Mu, e.Sigma, e.RoleCounts, e.Metrics)
                : e).ToArray();
            PromotionGate.Evaluate(new BenchmarkRunResult(baseRun.Metadata, tamperedScoreLb, baseRun.Fixtures, baseRun.SubmissionHashesByBotId, baseRun.Warnings), "cand", incumbentSlot)
                .Accepted.Should().BeFalse();

            // Empty OntologyDigest with PolicyDsl rejected
            var emptyOntMeta = new BenchmarkRunMetadata("gate-no-ont", ts, BenchmarkTrack.Eval, cfg.VerseId, cfg.LeagueId, cfg.Revision, cfg.CodeRev, cfg.CatalogRev,
                "", hc, cfg.CpuBudgetMs, cfg.CpuPolicy, cfg.Roster, null, baseRun.Fixtures.Count, seeds.Length, 2);
            var noOntInc = new ChampionSlot("v1", "l1", "dsl", "s", "inc", hc, 1, "c1", "k1", "", Sha("inc"), ts, "prev", 0.0, 1200.0, 25.0, 25.0 / 3.0,
                new[] { new ChampionHistoryEntry(1, ts, null, "inc", "prev", Sha("inc"), 0.0, 1200.0, 25.0, 25.0 / 3.0) });
            PromotionGate.Evaluate(new BenchmarkRunResult(emptyOntMeta, baseRun.Leaderboard, baseRun.Fixtures, baseRun.SubmissionHashesByBotId, baseRun.Warnings), "cand", noOntInc)
                .Accepted.Should().BeFalse();

            // Disconnected graph component between candidate and incumbent rejected
            var fx1 = new MatchFixture(0, "s1", 1, "", roster.Sides.ToArray(), new[] { "cand", "unrelated1" });
            var fx2 = new MatchFixture(1, "s1", 2, "", roster.Sides.ToArray(), new[] { "inc", "unrelated2" });
            var emptyM = new Dictionary<string, double>(StringComparer.Ordinal);
            var roleC = new Dictionary<string, int>(StringComparer.Ordinal) { ["contender"] = 1 };
            var discFixtures = new[]
            {
                new MatchFixtureResult(fx1, MatchEndReason.Completed, 0.3, 3, 1UL, null, new[]
                {
                    new SideMatchResult(0, "contender", 1, "cand", 1, false, false, null, 10, 3, 0.1, emptyM),
                    new SideMatchResult(1, "contender", 1, "unrelated1", 2, false, false, null, 10, 3, 0.1, emptyM)
                }, null),
                new MatchFixtureResult(fx2, MatchEndReason.Completed, 0.3, 3, 2UL, null, new[]
                {
                    new SideMatchResult(0, "contender", 1, "inc", 1, false, false, null, 10, 3, 0.1, emptyM),
                    new SideMatchResult(1, "contender", 1, "unrelated2", 2, false, false, null, 10, 3, 0.1, emptyM)
                }, null)
            };
            var discLb = new[]
            {
                new LeaderboardEntry("cand", "dsl", "s", SubmissionKind.PolicyDsl, Sha("cand"), CompetitorStatus.Ok, 1, 1, 0, 0, 0, 0, 3, 0.1, 0.1, 4.0, 1250.0, 28.0, 8.0, roleC, emptyM),
                new LeaderboardEntry("inc", "dsl", "s", SubmissionKind.PolicyDsl, Sha("inc"), CompetitorStatus.Ok, 1, 1, 0, 0, 0, 0, 3, 0.1, 0.1, 1.0, 1200.0, 25.0, 8.0, roleC, emptyM)
            };
            var discRun = new BenchmarkRunResult(
                new BenchmarkRunMetadata("disc", ts, BenchmarkTrack.Eval, "v1", "l1", 1, "c1", "k1", Sha("ont"), hc, 10.0, CpuBudgetPolicy.ForfeitSide, roster, null, 2, 2, 1),
                discLb, discFixtures,
                new Dictionary<string, string>(StringComparer.Ordinal) { ["cand"] = Sha("cand"), ["inc"] = Sha("inc") },
                Array.Empty<string>());
            PromotionGate.Evaluate(discRun, "cand", incumbentSlot).Accepted.Should().BeFalse();

            // Zero decisions in Timeout fixture rejected
            var timeoutZeroFx = new MatchFixture(0, "s1", 1, "", roster.Sides.ToArray(), new[] { "cand", "inc" });
            var timeoutZeroRes = new MatchFixtureResult(timeoutZeroFx, MatchEndReason.Timeout, 1.0, 10, 1UL, null, new[]
            {
                new SideMatchResult(0, "contender", 1, "cand", 1, false, false, null, 0, 0, 0.0, emptyM),
                new SideMatchResult(1, "contender", 1, "inc", 2, false, false, null, 10, 10, 0.1, emptyM)
            }, null);
            var timeoutZeroLb = new[]
            {
                new LeaderboardEntry("cand", "dsl", "s", SubmissionKind.PolicyDsl, Sha("cand"), CompetitorStatus.Ok, 2, 2, 0, 0, 0, 0, 3, 0.1, 0.1, 4.0, 1250.0, 28.0, 8.0,
                    new Dictionary<string, int>(StringComparer.Ordinal) { ["contender"] = 2 }, emptyM),
                new LeaderboardEntry("inc", "dsl", "s", SubmissionKind.PolicyDsl, Sha("inc"), CompetitorStatus.Ok, 2, 0, 2, 0, 0, 0, 13, 0.1, 0.1, 1.0, 1200.0, 25.0, 8.0,
                    new Dictionary<string, int>(StringComparer.Ordinal) { ["contender"] = 2 }, emptyM)
            };
            var timeoutZeroRun = new BenchmarkRunResult(
                new BenchmarkRunMetadata("tz", ts, BenchmarkTrack.Eval, "v1", "l1", 1, "c1", "k1", Sha("ont"), hc, 10.0, CpuBudgetPolicy.ForfeitSide, roster, null, 2, 2, 1),
                timeoutZeroLb,
                new[]
                {
                    timeoutZeroRes,
                    new MatchFixtureResult(timeoutZeroFx, MatchEndReason.Completed, 0.3, 3, 2UL, null, new[]
                    {
                        new SideMatchResult(0, "contender", 1, "cand", 1, false, false, null, 10, 3, 0.1, emptyM),
                        new SideMatchResult(1, "contender", 1, "inc", 2, false, false, null, 10, 3, 0.1, emptyM)
                    }, null)
                },
                new Dictionary<string, string>(StringComparer.Ordinal) { ["cand"] = Sha("cand"), ["inc"] = Sha("inc") },
                Array.Empty<string>());
            PromotionGate.Evaluate(timeoutZeroRun, "cand", incumbentSlot, minCompletionRate: 0.5).Accepted.Should().BeFalse();

            // Unrelated bots timing out does NOT dilute candidate/incumbent completion rate
            var ndOpenSkill = new OpenSkillEngine();
            ndOpenSkill.EnsureBot("cand");
            ndOpenSkill.EnsureBot("inc");
            ndOpenSkill.EnsureBot("unrelated1");
            ndOpenSkill.EnsureBot("unrelated2");
            ndOpenSkill.UpdateMatch(new[]
            {
                new TeamPerformance(1, new[] { "cand" }),
                new TeamPerformance(2, new[] { "inc" })
            });
            ndOpenSkill.UpdateMatch(new[]
            {
                new TeamPerformance(1, new[] { "unrelated1" }),
                new TeamPerformance(2, new[] { "unrelated2" })
            });
            ndOpenSkill.UpdateMatch(new[]
            {
                new TeamPerformance(1, new[] { "unrelated1" }),
                new TeamPerformance(2, new[] { "unrelated2" })
            });
            SkillRating candNdRating = ndOpenSkill.GetRating("cand");
            SkillRating incNdRating = ndOpenSkill.GetRating("inc");
            SkillRating u1NdRating = ndOpenSkill.GetRating("unrelated1");
            SkillRating u2NdRating = ndOpenSkill.GetRating("unrelated2");
            var roleC2 = new Dictionary<string, int>(StringComparer.Ordinal) { ["contender"] = 2 };
            var fxCandInc = new MatchFixture(0, "s1", 1, "", roster.Sides.ToArray(), new[] { "cand", "inc" });
            var fxUnrel1 = new MatchFixture(1, "s1", 2, "", roster.Sides.ToArray(), new[] { "unrelated1", "unrelated2" });
            var fxUnrel2 = new MatchFixture(2, "s1", 3, "", roster.Sides.ToArray(), new[] { "unrelated1", "unrelated2" });
            double ndAvgCpuMs = (10 * 1000.0 / Stopwatch.Frequency) / 3;
            var nonDilutedRun = new BenchmarkRunResult(
                new BenchmarkRunMetadata("nd", ts, BenchmarkTrack.Eval, "v1", "l1", 1, "c1", "k1", Sha("ont"), hc, 10.0, CpuBudgetPolicy.ForfeitSide, roster, null, 3, 3, 1),
                new[]
                {
                    new LeaderboardEntry("cand", "dsl", "s", SubmissionKind.PolicyDsl, Sha("cand"), CompetitorStatus.Ok, 1, 1, 0, 0, 0, 0, 3, ndAvgCpuMs, 0.1, ndOpenSkill.GetConservativeMu("cand"), ndOpenSkill.GetElo("cand"), candNdRating.Mu, candNdRating.Sigma, roleC, emptyM, Sha("ont")),
                    new LeaderboardEntry("inc", "dsl", "s", SubmissionKind.PolicyDsl, Sha("inc"), CompetitorStatus.Ok, 1, 0, 1, 0, 0, 0, 3, ndAvgCpuMs, 0.1, ndOpenSkill.GetConservativeMu("inc"), ndOpenSkill.GetElo("inc"), incNdRating.Mu, incNdRating.Sigma, roleC, emptyM, Sha("ont")),
                    new LeaderboardEntry("unrelated1", "dsl", "s", SubmissionKind.PolicyDsl, Sha("unrelated1"), CompetitorStatus.Ok, 2, 2, 0, 0, 0, 0, 6, ndAvgCpuMs, 0.1, ndOpenSkill.GetConservativeMu("unrelated1"), ndOpenSkill.GetElo("unrelated1"), u1NdRating.Mu, u1NdRating.Sigma, roleC2, emptyM, Sha("ont")),
                    new LeaderboardEntry("unrelated2", "dsl", "s", SubmissionKind.PolicyDsl, Sha("unrelated2"), CompetitorStatus.Ok, 2, 0, 2, 0, 0, 0, 6, ndAvgCpuMs, 0.1, ndOpenSkill.GetConservativeMu("unrelated2"), ndOpenSkill.GetElo("unrelated2"), u2NdRating.Mu, u2NdRating.Sigma, roleC2, emptyM, Sha("ont"))
                },
                new[]
                {
                    new MatchFixtureResult(fxCandInc, MatchEndReason.Completed, 0.3, 3, 1UL, null, new[]
                    {
                        new SideMatchResult(0, "contender", 1, "cand", 1, false, false, null, 10, 3, 0.1, emptyM),
                        new SideMatchResult(1, "contender", 1, "inc", 2, false, false, null, 10, 3, 0.1, emptyM)
                    }, null),
                    new MatchFixtureResult(fxUnrel1, MatchEndReason.Timeout, 1.0, 10, 2UL, null, new[]
                    {
                        new SideMatchResult(0, "contender", 1, "unrelated1", 1, false, false, null, 10, 3, 0.1, emptyM),
                        new SideMatchResult(1, "contender", 1, "unrelated2", 2, false, false, null, 10, 3, 0.1, emptyM)
                    }, null),
                    new MatchFixtureResult(fxUnrel2, MatchEndReason.Timeout, 1.0, 10, 3UL, null, new[]
                    {
                        new SideMatchResult(0, "contender", 1, "unrelated1", 1, false, false, null, 10, 3, 0.1, emptyM),
                        new SideMatchResult(1, "contender", 1, "unrelated2", 2, false, false, null, 10, 3, 0.1, emptyM)
                    }, null)
                },
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["cand"] = Sha("cand"),
                    ["inc"] = Sha("inc"),
                    ["unrelated1"] = Sha("unrelated1"),
                    ["unrelated2"] = Sha("unrelated2")
                },
                Array.Empty<string>());
            PromotionGate.Evaluate(nonDilutedRun, "cand", incumbentSlot, minCompletionRate: 0.9).Accepted.Should().BeTrue();

            // 3. BenchmarkReportWriter creates missing parent dirs & escapes Markdown pipe/newlines
            string tempOut = Path.Combine(Path.GetTempPath(), "valhalla-report-test-" + Guid.NewGuid().ToString("N"));
            try
            {
                string jsonPath = Path.Combine(tempOut, "nested", "a", "report.json");
                string ndjsonPath = Path.Combine(tempOut, "nested", "b", "telemetry.ndjson");
                BenchmarkReportWriter.WriteJson(nonDilutedRun, jsonPath);
                BenchmarkReportWriter.WriteTelemetryNdjson(nonDilutedRun, ndjsonPath);
                File.Exists(jsonPath).Should().BeTrue();
                File.Exists(ndjsonPath).Should().BeTrue();

                var pipeLb = new[]
                {
                    new LeaderboardEntry("bot|line\nbreak", "a", "s", SubmissionKind.BuiltIn, Sha("x"), CompetitorStatus.Ok,
                        1, 1, 0, 0, 0, 0, 1, 0.1, 0.1, 1.0, 1200.0, 25.0, 8.0, roleC, emptyM)
                };
                string pipeMd = BenchmarkReportWriter.FormatMarkdown(new BenchmarkRunResult(
                    nonDilutedRun.Metadata, pipeLb, nonDilutedRun.Fixtures, nonDilutedRun.SubmissionHashesByBotId, nonDilutedRun.Warnings));
                pipeMd.Should().Contain(@"bot\|line break");
            }
            finally
            {
                if (Directory.Exists(tempOut)) Directory.Delete(tempOut, recursive: true);
            }
        }

        [Test]
        public void SoulW1C_Regressions_WarmupGating_OntologyMeta_ParallelOce_Markdown_AndCombinedWarning()
        {
            var hc = HostDeterminismClass.Current();
            var roster = VerseRosterSpec.Asymmetric(new SideSpec("convoy", 1), new SideSpec("raider", 1));
            var seeds = new[] { new ScenarioSeedSpec("s1", 1), new ScenarioSeedSpec("s2", 2) };
            var bots = new[] { "inc", "cand" };
            var ts = new DateTimeOffset(2026, 12, 23, 6, 0, 0, TimeSpan.Zero);

            // 1. P3: Replay envelope persists CpuWarmupCalls & CpuConsecutiveViolationsToForfeit and Verifier rejects mismatches
            var cfgWarm = new VerseConfig("escort", 2, "escort", "code2", "cat2", hc, roster, 1.0, 0.1,
                cpuBudgetMs: 10.0, cpuPolicy: CpuBudgetPolicy.ForfeitSide, ontologyDigest: Sha("ont2"),
                cpuWarmupCalls: 2, cpuConsecutiveViolationsToForfeit: 3);
            var cfgDefault = new VerseConfig("escort", 2, "escort", "code2", "cat2", hc, roster, 1.0, 0.1,
                cpuBudgetMs: 10.0, cpuPolicy: CpuBudgetPolicy.ForfeitSide, ontologyDigest: Sha("ont2"),
                cpuWarmupCalls: 0, cpuConsecutiveViolationsToForfeit: 1);
            var fx1 = new MatchFixture(0, "s1", 1, "m0", roster.Sides.ToArray(), new[] { "inc", "cand" });
            string[] pairHashes = { Sha("inc"), Sha("cand") };
            MatchFixtureResult mrWarm = ValhallaMatchRunner.Run(new PipelineTestHost(cfgWarm, 3, "cand"), fx1,
                new[] { new TestBrain("inc", 0, (t, s) => new[] { (byte)t }), new TestBrain("cand", 0, (t, s) => new[] { (byte)t }) },
                captureReplay: true,
                submissionHashes: pairHashes);
            MatchFixtureResult mrDefault = ValhallaMatchRunner.Run(new PipelineTestHost(cfgDefault, 3, "cand"), fx1,
                new[] { new TestBrain("inc", 0, (t, s) => new[] { (byte)t }), new TestBrain("cand", 0, (t, s) => new[] { (byte)t }) },
                captureReplay: true,
                submissionHashes: pairHashes);

            byte[] warmBytes = mrWarm.Replay!.ToBytes();
            ValhallaReplayEnvelope decodedWarm = ValhallaReplayEnvelope.Read(warmBytes);
            decodedWarm.CpuWarmupCalls.Should().Be(2);
            decodedWarm.CpuConsecutiveViolationsToForfeit.Should().Be(3);

            ValhallaReplayVerifier.Verify(decodedWarm, mrWarm.Replay!).IsMatch.Should().BeTrue();
            ValhallaReplayVerifier.Verify(mrWarm.Replay, mrDefault.Replay!).IsMatch.Should().BeFalse();
            ValhallaReplayVerifier.Verify(mrWarm.Replay, new PipelineTestHost(cfgDefault, 3, "cand"), fx1,
                new[] { new TestBrain("inc", 0, (t, s) => new[] { (byte)t }), new TestBrain("cand", 0, (t, s) => new[] { (byte)t }) },
                pairHashes)
                .IsMatch.Should().BeFalse();

            var cfgWarmConsecDiff = new VerseConfig("escort", 2, "escort", "code2", "cat2", hc, roster, 1.0, 0.1,
                cpuBudgetMs: 10.0, cpuPolicy: CpuBudgetPolicy.ForfeitSide, ontologyDigest: Sha("ont2"),
                cpuWarmupCalls: 2, cpuConsecutiveViolationsToForfeit: 1);
            MatchFixtureResult mrConsecDiff = ValhallaMatchRunner.Run(new PipelineTestHost(cfgWarmConsecDiff, 3, "cand"), fx1,
                new[] { new TestBrain("inc", 0, (t, s) => new[] { (byte)t }), new TestBrain("cand", 0, (t, s) => new[] { (byte)t }) },
                captureReplay: true,
                submissionHashes: pairHashes);
            ValhallaReplayVerifier.Verify(mrWarm.Replay, mrConsecDiff.Replay!).IsMatch.Should().BeFalse();
            ValhallaReplayVerifier.Verify(mrWarm.Replay, new PipelineTestHost(cfgWarmConsecDiff, 3, "cand"), fx1,
                new[] { new TestBrain("inc", 0, (t, s) => new[] { (byte)t }), new TestBrain("cand", 0, (t, s) => new[] { (byte)t }) },
                pairHashes)
                .IsMatch.Should().BeFalse();

            // 2. P3d & P3b: Warmup within budget finishes Ok & passes gate; exceeding gate limits or 0 post-warmup calls fails
            var metaDslOk = new Dictionary<string, BotEntryMeta>(StringComparer.Ordinal)
            {
                ["inc"] = new BotEntryMeta("dsl", "escort", SubmissionKind.PolicyDsl, Sha("inc"), Sha("ont2")),
                ["cand"] = new BotEntryMeta("dsl", "escort", SubmissionKind.PolicyDsl, Sha("cand"), Sha("ont2"))
            };
            var slowWarmupCfg = new VerseConfig("escort", 2, "escort", "code2", "cat2", hc, roster, 1.0, 0.1,
                cpuBudgetMs: 5.0, cpuPolicy: CpuBudgetPolicy.ForfeitSide, ontologyDigest: Sha("ont2"),
                cpuWarmupCalls: 1, cpuConsecutiveViolationsToForfeit: 1);
            BenchmarkRunResult warmupOkRun = ValhallaTournamentRunner.Run(
                "warmup-ok", BenchmarkTrack.Eval, slowWarmupCfg, new[] { seeds[0] }, bots, metaDslOk,
                () => new PipelineTestHost(slowWarmupCfg, completeAtTick: 4, winnerBotId: "cand"),
                id => new TestBrain(id, 0, (t, s) =>
                {
                    if (id == "cand" && t == 1) Thread.Sleep(35); // warmup JIT pause covered by cpuWarmupCalls=1
                    return new[] { (byte)t };
                }),
                ts, mirrors: 2);

            LeaderboardEntry candEntry = warmupOkRun.Leaderboard.Single(e => e.BotId == "cand");
            candEntry.Status.Should().Be(CompetitorStatus.Ok);
            candEntry.Disqualified.Should().Be(0);
            candEntry.AvgCpuMs.Should().BeGreaterThan(5.0); // raw avg exceeds budget, post-warmup does not
            candEntry.OntologyDigest.Should().Be(Sha("ont2"));

            var bootstrapSlot = new ChampionSlot(
                "escort", "escort", "dsl", "escort", "inc", hc,
                verseRev: 1, codeRev: "code1", catalogRev: "cat1", ontologyDigest: Sha("ont1"),
                sourceSha256: Sha("inc"), promotedUtc: ts, evalRunId: "",
                conservativeScore: 0.0, elo: 1200.0, mu: 25.0, sigma: 25.0 / 3.0);

            // Default maxCpuWarmupCalls=0 rejects warmupOkRun, while maxCpuWarmupCalls=1 accepts it
            PromotionGate.Evaluate(warmupOkRun, "cand", bootstrapSlot, minLift: 0.0, minMatches: 1, minMatchesPerRole: 1, allowBaselineBootstrap: true)
                .Accepted.Should().BeFalse();
            PromotionGate.Evaluate(warmupOkRun, "cand", bootstrapSlot, minLift: 0.0, minMatches: 1, minMatchesPerRole: 1, allowBaselineBootstrap: true,
                maxCpuWarmupCalls: 1, maxCpuConsecutiveViolationsToForfeit: 1).Accepted.Should().BeTrue();

            // P3d: Disqualified if maxCpuConsecutiveViolationsToForfeit exceeded
            var relaxedConsecCfg = new VerseConfig("escort", 2, "escort", "code2", "cat2", hc, roster, 1.0, 0.1,
                cpuBudgetMs: 10.0, cpuPolicy: CpuBudgetPolicy.ForfeitSide, ontologyDigest: Sha("ont2"),
                cpuWarmupCalls: 0, cpuConsecutiveViolationsToForfeit: 3);
            BenchmarkRunResult consecRun = ValhallaTournamentRunner.Run(
                "consec-exceed", BenchmarkTrack.Eval, relaxedConsecCfg, new[] { seeds[0] }, bots, metaDslOk,
                () => new PipelineTestHost(relaxedConsecCfg, completeAtTick: 3, winnerBotId: "cand"),
                id => new TestBrain(id, 0, (t, s) => new[] { (byte)t }), ts, mirrors: 2);
            PromotionGate.Evaluate(consecRun, "cand", bootstrapSlot, minLift: 0.0, minMatches: 1, minMatchesPerRole: 1, allowBaselineBootstrap: true,
                maxCpuWarmupCalls: 0, maxCpuConsecutiveViolationsToForfeit: 1).Accepted.Should().BeFalse();

            // P3d: Zero post-warmup decisions rejected even when maxCpuWarmupCalls matches config
            var allWarmupCfg = new VerseConfig("escort", 2, "escort", "code2", "cat2", hc, roster, 1.0, 0.1,
                cpuBudgetMs: 10.0, cpuPolicy: CpuBudgetPolicy.ForfeitSide, ontologyDigest: Sha("ont2"),
                cpuWarmupCalls: 5, cpuConsecutiveViolationsToForfeit: 1);
            BenchmarkRunResult zeroPostWarmRun = ValhallaTournamentRunner.Run(
                "zero-post-warm", BenchmarkTrack.Eval, allWarmupCfg, new[] { seeds[0] }, bots, metaDslOk,
                () => new PipelineTestHost(allWarmupCfg, completeAtTick: 3, winnerBotId: "cand"),
                id => new TestBrain(id, 0, (t, s) => new[] { (byte)t }), ts, mirrors: 2);
            PromotionGate.Evaluate(zeroPostWarmRun, "cand", bootstrapSlot, minLift: 0.0, minMatches: 1, minMatchesPerRole: 1, allowBaselineBootstrap: true,
                maxCpuWarmupCalls: 5, maxCpuConsecutiveViolationsToForfeit: 1).Accepted.Should().BeFalse();

            // 3. Finding 3: PolicyDsl BotEntryMeta.OntologyDigest missing or mismatched fails PromotionGate
            var metaEmptyOnt = new Dictionary<string, BotEntryMeta>(StringComparer.Ordinal)
            {
                ["inc"] = new BotEntryMeta("dsl", "escort", SubmissionKind.PolicyDsl, Sha("inc"), Sha("ont2")),
                ["cand"] = new BotEntryMeta("dsl", "escort", SubmissionKind.PolicyDsl, Sha("cand"), null)
            };
            BenchmarkRunResult emptyBotOntRun = ValhallaTournamentRunner.Run(
                "empty-bot-ont", BenchmarkTrack.Eval, cfgDefault, new[] { seeds[0] }, bots, metaEmptyOnt,
                () => new PipelineTestHost(cfgDefault, completeAtTick: 3, winnerBotId: "cand"),
                id => new TestBrain(id, 0, (t, s) => new[] { (byte)t }), ts, mirrors: 2);
            PromotionGate.Evaluate(emptyBotOntRun, "cand", bootstrapSlot, minLift: 0.0, minMatches: 1, minMatchesPerRole: 1, allowBaselineBootstrap: true)
                .Accepted.Should().BeFalse();

            var metaMismatchOnt = new Dictionary<string, BotEntryMeta>(StringComparer.Ordinal)
            {
                ["inc"] = new BotEntryMeta("dsl", "escort", SubmissionKind.PolicyDsl, Sha("inc"), Sha("ont2")),
                ["cand"] = new BotEntryMeta("dsl", "escort", SubmissionKind.PolicyDsl, Sha("cand"), Sha("wrong-ont"))
            };
            BenchmarkRunResult mismatchBotOntRun = ValhallaTournamentRunner.Run(
                "mismatch-bot-ont", BenchmarkTrack.Eval, cfgDefault, new[] { seeds[0] }, bots, metaMismatchOnt,
                () => new PipelineTestHost(cfgDefault, completeAtTick: 3, winnerBotId: "cand"),
                id => new TestBrain(id, 0, (t, s) => new[] { (byte)t }), ts, mirrors: 2);
            PromotionGate.Evaluate(mismatchBotOntRun, "cand", bootstrapSlot, minLift: 0.0, minMatches: 1, minMatchesPerRole: 1, allowBaselineBootstrap: true)
                .Accepted.Should().BeFalse();

            // 4. Finding 4: Parallel.For unwraps non-matching OperationCanceledException instead of wrapping in AggregateException
            using var outerCts = new CancellationTokenSource();
            using var innerCts = new CancellationTokenSource();
            innerCts.Cancel();
            Assert.Throws<OperationCanceledException>(() =>
                ValhallaTournamentRunner.Run(
                    "par-oce", BenchmarkTrack.Dev, cfgDefault, seeds, bots, metaDslOk,
                    () => new PipelineTestHost(cfgDefault, 3),
                    id => new TestBrain(id, 0, (t, s) =>
                    {
                        outerCts.Cancel();
                        throw new OperationCanceledException(innerCts.Token);
                    }),
                    ts, mirrors: 2, maxParallelism: 2, cancellationToken: outerCts.Token));

            // 5. Finding 5: BenchmarkReportWriter escapes backslashes before pipes, backticks, newlines & SubmissionCardMarkdown
            var strangeMetrics = new Dictionary<string, double>(StringComparer.Ordinal) { ["k`1|2\\3\n4"] = 1.5 };
            var roleC = new Dictionary<string, int>(StringComparer.Ordinal) { ["convoy"] = 1 };
            var strangeLb = new[]
            {
                new LeaderboardEntry(@"a\|b", "arch`x", "strat|y", SubmissionKind.PolicyDsl, Sha("x"), CompetitorStatus.Ok,
                    1, 1, 0, 0, 0, 0, 1, 0.1, 0.1, 1.0, 1200.0, 25.0, 8.0, roleC, strangeMetrics, Sha("ont2"))
            };
            var strangeRun = new BenchmarkRunResult(warmupOkRun.Metadata, strangeLb, warmupOkRun.Fixtures, warmupOkRun.SubmissionHashesByBotId, warmupOkRun.Warnings);
            string mdOut = BenchmarkReportWriter.FormatMarkdown(strangeRun);
            mdOut.Should().Contain(@"a\\\|b");
            mdOut.Should().Contain(@"k\`1\|2\\3 4");

            var subReport = new BenchmarkSubmissionReport(
                "sub|1", "eval|1", ts, BenchmarkTrack.Eval, "escort", "escort", hc,
                "cand`1|a\\b", "inc", Sha("c"), Sha("inc"),
                new PromotionVerdict(true, new[] { "ok|reason`1\nline2" }, 1.0, null, null, "cand`1|a\\b", "inc"),
                mdOut);
            string cardMd = BenchmarkReportWriter.FormatSubmissionCardMarkdown(subReport);
            cardMd.Should().Contain(@"sub\|1");
            cardMd.Should().Contain("``cand`1|a\\b``");
            cardMd.Should().Contain(@"ok\|reason\`1 line2");

            // 6. Finding 7: Fixture with BOTH CPU forfeit and Faulted emits both reasons in warning
            var bothCfg = new VerseConfig("escort", 2, "escort", "code2", "cat2", hc, roster, 1.0, 0.1,
                cpuBudgetMs: 1.0, cpuPolicy: CpuBudgetPolicy.ForfeitSide, ontologyDigest: Sha("ont2"));
            var builtInMeta = new Dictionary<string, BotEntryMeta>(StringComparer.Ordinal)
            {
                ["inc"] = new BotEntryMeta("a", "s", SubmissionKind.BuiltIn, Sha("inc")),
                ["cand"] = new BotEntryMeta("a", "s", SubmissionKind.BuiltIn, Sha("cand"))
            };
            BenchmarkRunResult combinedRun = ValhallaTournamentRunner.Run(
                "forfeit-and-fault", BenchmarkTrack.Dev, bothCfg, new[] { seeds[0] }, bots, builtInMeta,
                () => new PipelineTestHost(bothCfg, completeAtTick: 3),
                id => new TestBrain(id, 0, (t, s) =>
                {
                    if (id == "cand" && t == 1) Thread.Sleep(15); // triggers CPU forfeit on tick 1
                    if (id == "inc" && t == 2) throw new InvalidOperationException("crash after forfeit"); // faults fixture on tick 2
                    return new[] { (byte)t };
                }),
                ts, mirrors: 1);
            combinedRun.Warnings.Should().Contain(w => w.Contains("CPU-forfeited") && w.Contains("Faulted"));
        }

        [Test]
        public void Round2_DisposeFaultPreservesPostWarmup_DisposeCancellationPropagates_ReportEscapingAndRoster_AndForfeitRankClamp()
        {
            var hc = HostDeterminismClass.Current();
            var roster = VerseRosterSpec.Asymmetric(new SideSpec("convoy", 2), new SideSpec("raider", 1));
            var seeds = new[] { new ScenarioSeedSpec("s1", 1) };
            var bots = new[] { "inc", "cand" };
            var ts = new DateTimeOffset(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);
            var meta = new Dictionary<string, BotEntryMeta>(StringComparer.Ordinal)
            {
                ["inc"] = new BotEntryMeta("a", "s", SubmissionKind.BuiltIn, Sha("inc")),
                ["cand"] = new BotEntryMeta("a", "s", SubmissionKind.BuiltIn, Sha("cand"))
            };

            // 1. Dispose() fault preserves PostWarmupDecisionStopwatchTicks & PostWarmupDecisionCalls (does not overwrite with -1L -> un-warmed totals)
            var warmCfg = new VerseConfig("escort", 1, "escort", "c1", "k1", hc, roster, 1.0, 0.1,
                cpuBudgetMs: 10.0, cpuPolicy: CpuBudgetPolicy.ForfeitSide, cpuWarmupCalls: 1, cpuConsecutiveViolationsToForfeit: 1);
            BenchmarkRunResult disposeFaultRun = ValhallaTournamentRunner.Run(
                "dispose-postwarmup", BenchmarkTrack.Dev, warmCfg, seeds, bots, meta,
                () => new PipelineTestHost(warmCfg, completeAtTick: 3, winnerBotId: "cand"),
                id => new TestBrain(
                    id,
                    0,
                    (t, s) =>
                    {
                        if (id == "cand" && t == 1) Thread.Sleep(35);
                        return new[] { (byte)t };
                    },
                    onDispose: id == "cand" ? () => throw new InvalidOperationException("dispose boom") : (Action?)null),
                ts, mirrors: 1);

            disposeFaultRun.Fixtures.Should().HaveCount(1);
            disposeFaultRun.Fixtures[0].EndReason.Should().Be(MatchEndReason.Faulted);
            SideMatchResult candDisposeRes = disposeFaultRun.Fixtures[0].SideResults.Single(sr => sr.BotId == "cand");
            candDisposeRes.Faulted.Should().BeTrue();
            candDisposeRes.FaultMessage.Should().Be("dispose boom");
            candDisposeRes.DecisionCalls.Should().Be(3);
            candDisposeRes.PostWarmupDecisionCalls.Should().Be(2);
            candDisposeRes.PostWarmupDecisionStopwatchTicks.Should().BeLessThan(candDisposeRes.DecisionStopwatchTicks);

            // 2. OperationCanceledException from Dispose() propagates when cancellationToken.IsCancellationRequested (seq & parallel),
            //    while rogue OperationCanceledException without token cancellation still becomes Faulted.
            foreach (int par in new[] { 1, 2 })
            {
                using var cts = new CancellationTokenSource();
                Assert.Throws<OperationCanceledException>(() =>
                    ValhallaTournamentRunner.Run(
                        $"dispose-oce-{par}", BenchmarkTrack.Dev, warmCfg, seeds, bots, meta,
                        () => new PipelineTestHost(warmCfg, completeAtTick: 2),
                        id => new TestBrain(
                            id,
                            0,
                            (t, s) => new[] { (byte)t },
                            onDispose: id == "cand"
                                ? () =>
                                {
                                    cts.Cancel();
                                    throw new OperationCanceledException(cts.Token);
                                }
                                : (Action?)null),
                        ts, mirrors: 1, maxParallelism: par, cancellationToken: cts.Token));
            }

            using var activeCts = new CancellationTokenSource();
            BenchmarkRunResult rogueOceRun = ValhallaTournamentRunner.Run(
                "dispose-rogue-oce", BenchmarkTrack.Dev, warmCfg, seeds, bots, meta,
                () => new PipelineTestHost(warmCfg, completeAtTick: 2),
                id => new TestBrain(
                    id,
                    0,
                    (t, s) => new[] { (byte)t },
                    onDispose: id == "cand" ? () => throw new OperationCanceledException() : (Action?)null),
                ts, mirrors: 1, cancellationToken: activeCts.Token);
            rogueOceRun.Fixtures[0].EndReason.Should().Be(MatchEndReason.Faulted);

            // 3. BenchmarkReportWriter: JSON includes Roster, Markdown includes Disqualified/Faulted/Warnings and escapes <, >, &, [, ]
            string json = BenchmarkReportWriter.FormatJson(disposeFaultRun);
            using (JsonDocument doc = JsonDocument.Parse(json))
            {
                JsonElement rosterEl = doc.RootElement.GetProperty("metadata").GetProperty("roster");
                rosterEl.GetProperty("sideCount").GetInt32().Should().Be(2);
                rosterEl.GetProperty("totalUnits").GetInt32().Should().Be(3);
                rosterEl.GetProperty("isSymmetric").GetBoolean().Should().BeFalse();
                rosterEl.GetProperty("distinctRoles").EnumerateArray().Select(x => x.GetString()).Should().Equal("convoy", "raider");
                JsonElement sidesEl = rosterEl.GetProperty("sides");
                sidesEl.GetArrayLength().Should().Be(2);
                sidesEl[0].GetProperty("roleId").GetString().Should().Be("convoy");
                sidesEl[0].GetProperty("unitCount").GetInt32().Should().Be(2);
                sidesEl[1].GetProperty("roleId").GetString().Should().Be("raider");
                sidesEl[1].GetProperty("unitCount").GetInt32().Should().Be(1);
            }

            var roleCounts = new Dictionary<string, int>(StringComparer.Ordinal) { ["convoy"] = 1 };
            var xssMetrics = new Dictionary<string, double>(StringComparer.Ordinal) { ["<img src=x>&[link](js)"] = 1.0 };
            var xssMeta = new BenchmarkRunMetadata(
                "run<script>alert(1)</script>&[click](javascript:alert(1))",
                ts, BenchmarkTrack.Eval, "escort", "escort", 1, "c1", "k1", Sha("ont"), hc,
                10.0, CpuBudgetPolicy.ForfeitSide, roster, null, 1, 1, 1);
            var xssLb = new[]
            {
                new LeaderboardEntry("bot<script>&[click](http://x)", "a", "s", SubmissionKind.BuiltIn, Sha("x"),
                    CompetitorStatus.Faulted, 1, 0, 0, 0, disqualified: 2, faulted: 3, 1, 0.1, 0.1, 1.0, 1200.0, 25.0, 8.0, roleCounts, xssMetrics)
            };
            var xssRun = new BenchmarkRunResult(
                xssMeta, xssLb, disposeFaultRun.Fixtures, disposeFaultRun.SubmissionHashesByBotId,
                new[] { "Fixture 0 <script>bad</script> & [link](bad)" });
            string md = BenchmarkReportWriter.FormatMarkdown(xssRun);
            md.Should().Contain("| Disqualified | Faulted |");
            md.Should().Contain("| 2 | 3 |");
            md.Should().Contain("## Warnings");
            md.Should().Contain("run&lt;script&gt;alert(1)&lt;/script&gt;&amp;\\[click\\](javascript:alert(1))");
            md.Should().Contain("| bot&lt;script&gt;&amp;\\[click\\](http://x) |");
            md.Should().Contain("- Fixture 0 &lt;script&gt;bad&lt;/script&gt; &amp; \\[link\\](bad)");
            md.Should().Contain("&lt;img src=x&gt;&amp;\\[link\\](js)=1");
            md.Should().NotContain("<script>alert");
            md.Should().NotContain("<img");
            md.Should().NotContain("[click](javascript:");
            md.Should().NotContain("[link](bad)");

            var xssCard = new BenchmarkSubmissionReport(
                "sub<script>&[click](javascript:1)", "run1", ts, BenchmarkTrack.Eval, "escort", "escort", hc,
                "cand", "inc", Sha("c"), Sha("inc"),
                new PromotionVerdict(false, new[] { "<img src=x> & [bad](javascript:2)" }, -0.1, null, null, "cand", "inc"),
                "");
            string xssCardMd = BenchmarkReportWriter.FormatSubmissionCardMarkdown(xssCard);
            xssCardMd.Should().Contain("sub&lt;script&gt;&amp;\\[click\\](javascript:1)");
            xssCardMd.Should().Contain("&lt;img src=x&gt; &amp; \\[bad\\](javascript:2)");
            xssCardMd.Should().NotContain("<script>");
            xssCardMd.Should().NotContain("<img");

            // 4. ValhallaMatchRunner forfeitRank saturates at int.MaxValue and validates placements >= 1
            var symRoster = VerseRosterSpec.Symmetric(2);
            var symCfg = new VerseConfig("duel", 1, "duel", "c1", "k1", hc, symRoster, 1.0, 0.1,
                cpuBudgetMs: 2.0, cpuPolicy: CpuBudgetPolicy.ForfeitSide);
            var symFx = new MatchFixture(0, "s1", 1, "m0", symRoster.Sides.ToArray(), new[] { "fast", "slow" });

            MatchFixtureResult maxRankRes = ValhallaMatchRunner.Run(
                new CustomPlacementsHost(symCfg, new[] { int.MaxValue, 1 }),
                symFx,
                new[]
                {
                    new TestBrain("fast", 0, (t, s) => new[] { (byte)t }),
                    new TestBrain("slow", 0, (t, s) => { Thread.Sleep(15); return new[] { (byte)t }; })
                });
            maxRankRes.EndReason.Should().Be(MatchEndReason.Completed);
            maxRankRes.SideResults[0].Rank.Should().Be(int.MaxValue);
            maxRankRes.SideResults[1].Disqualified.Should().BeTrue();
            maxRankRes.SideResults[1].Rank.Should().Be(int.MaxValue);

            MatchFixtureResult badPlacementRes = ValhallaMatchRunner.Run(
                new CustomPlacementsHost(symCfg, new[] { 0, 1 }),
                symFx,
                new[]
                {
                    new TestBrain("fast", 0, (t, s) => new[] { (byte)t }),
                    new TestBrain("slow", 0, (t, s) => new[] { (byte)t })
                });
            badPlacementRes.EndReason.Should().Be(MatchEndReason.Faulted);
            badPlacementRes.FaultMessage.Should().Contain(">= 1");
        }

        [Test]
        public void Round3_HostFaultPropagation_RogueOceIsolation_AnchorWarning_AndNonSeekableCap()
        {
            var hc = HostDeterminismClass.Current();
            var roster = VerseRosterSpec.Symmetric(2);
            var cfg = new VerseConfig("duel", 1, "duel", "c1", "k1", hc, roster, 1.0, 0.1,
                cpuBudgetMs: 10.0, cpuPolicy: CpuBudgetPolicy.ForfeitSide);
            var seeds = new[] { new ScenarioSeedSpec("s1", 1) };
            var bots = new[] { "a", "b" };
            var meta = bots.ToDictionary(x => x, x => new BotEntryMeta("arch", "strat", SubmissionKind.BuiltIn, Sha(x)), StringComparer.Ordinal);
            var ts = new DateTimeOffset(2027, 1, 1, 16, 0, 0, TimeSpan.Zero);
            var fixture = new MatchFixture(0, "s1", 1, "", roster.Sides.ToArray(), bots);

            // 1. Host exceptions in ReadMetrics, SimTime, TickCount, ComputeStateDigest, DrainRecordedCommands
            //    propagate MatchEndReason.Faulted, preserve frame TickCount >= maxFrameTick, mark status Faulted, and fail PromotionGate.
            foreach (HostFaultMode mode in new[]
            {
                HostFaultMode.ReadMetricsThrow,
                HostFaultMode.SimTimeThrow,
                HostFaultMode.TickCountThrow,
                HostFaultMode.ComputeDigestThrow,
                HostFaultMode.DrainCommandsThrow
            })
            {
                var brains = new[]
                {
                    new TestBrain("a", 0, (t, s) => new[] { (byte)t }),
                    new TestBrain("b", 0, (t, s) => new[] { (byte)t })
                };
                MatchFixtureResult res = ValhallaMatchRunner.Run(new HostFaultProbeHost(cfg, mode), fixture, brains, captureReplay: true);
                res.EndReason.Should().Be(MatchEndReason.Faulted, $"mode {mode} must fault");
                res.SideResults.Should().OnlyContain(sr => !sr.Faulted, $"host fault {mode} should not blame a side brain");
                res.Replay.Should().NotBeNull();
                res.Replay!.EndReason.Should().Be(MatchEndReason.Faulted);
                res.Replay.TickCount.Should().BeGreaterThanOrEqualTo(2L);

                BenchmarkRunResult tourney = ValhallaTournamentRunner.Run(
                    $"r3-host-{mode}", BenchmarkTrack.Eval, cfg, seeds, bots, meta,
                    () => new HostFaultProbeHost(cfg, mode),
                    id => new TestBrain(id, 0, (t, s) => new[] { (byte)t }),
                    ts, mirrors: 1);
                tourney.Leaderboard.Should().OnlyContain(e => e.Status == CompetitorStatus.Faulted);
                PromotionGate.Evaluate(tourney, "a", minCompletionRate: 0.0).Accepted.Should().BeFalse();
            }

            // 2. Non-token OperationCanceledException thrown by host or brainFactory isolates fixture as Faulted instead of aborting tournament.
            using var activeCts = new CancellationTokenSource();
            foreach (HostFaultMode oceMode in new[]
            {
                HostFaultMode.InitRogueOce,
                HostFaultMode.StepRogueOce,
                HostFaultMode.DrainCommandsRogueOce,
                HostFaultMode.ComputeDigestRogueOce,
                HostFaultMode.GetPlacementsRogueOce,
                HostFaultMode.ReadMetricsRogueOce,
                HostFaultMode.SimTimeRogueOce
            })
            {
                BenchmarkRunResult oceRun = ValhallaTournamentRunner.Run(
                    $"r3-oce-{oceMode}", BenchmarkTrack.Dev, cfg, seeds, bots, meta,
                    () => new HostFaultProbeHost(cfg, oceMode),
                    id => new TestBrain(id, 0, (t, s) => new[] { (byte)t }),
                    ts, mirrors: 1, cancellationToken: activeCts.Token);
                oceRun.Fixtures[0].EndReason.Should().Be(MatchEndReason.Faulted, $"rogue OCE in {oceMode} must isolate as Faulted");
                oceRun.Leaderboard.Should().OnlyContain(e => e.Status == CompetitorStatus.Faulted);
            }

            BenchmarkRunResult factoryOceRun = ValhallaTournamentRunner.Run(
                "r3-factory-oce", BenchmarkTrack.Dev, cfg, seeds, bots, meta,
                () => new HostFaultProbeHost(cfg, HostFaultMode.None),
                id => id == "b"
                    ? throw new OperationCanceledException()
                    : new TestBrain(id, 0, (t, s) => new[] { (byte)t }),
                ts, mirrors: 1, cancellationToken: activeCts.Token);
            factoryOceRun.Fixtures[0].EndReason.Should().Be(MatchEndReason.Faulted);
            factoryOceRun.Leaderboard.First(e => e.BotId == "b").Status.Should().Be(CompetitorStatus.Faulted);

            // 3. Missing anchorBotId emits a clear warning in result.Warnings
            BenchmarkRunResult missingAnchorRun = ValhallaTournamentRunner.Run(
                "r3-missing-anchor", BenchmarkTrack.Dev, cfg, seeds, bots, meta,
                () => new PipelineTestHost(cfg, completeAtTick: 2),
                id => new TestBrain(id, 0, (t, s) => new[] { (byte)t }),
                ts, mirrors: 1, anchorBotId: "typo_anchor_bot");
            missingAnchorRun.Warnings.Should().Contain(w => w.Contains("typo_anchor_bot") && w.Contains("AnchorBotId"));

            // 4. Non-seekable stream exceeding MaxNonSeekableEnvelopeBytes is rejected cleanly without OOM
            using var oversizeStream = new StreamingOversizeEnvelopeStream(cfg);
            Assert.Throws<InvalidDataException>(() => ValhallaReplayEnvelope.Read(oversizeStream));

            // 5. Loop-header host.IsCompleted and host.TickCount throws/rogue-OCE isolate as host Faulted
            foreach (HostFaultMode loopHeaderMode in new[]
            {
                HostFaultMode.IsCompletedThrow,
                HostFaultMode.IsCompletedRogueOce,
                HostFaultMode.LoopHeaderTickCountThrow,
                HostFaultMode.LoopHeaderTickCountRogueOce
            })
            {
                var brains = new[]
                {
                    new TestBrain("a", 0, (t, s) => new[] { (byte)t }),
                    new TestBrain("b", 0, (t, s) => new[] { (byte)t })
                };
                MatchFixtureResult loopRes = ValhallaMatchRunner.Run(new HostFaultProbeHost(cfg, loopHeaderMode), fixture, brains, cancellationToken: activeCts.Token);
                loopRes.EndReason.Should().Be(MatchEndReason.Faulted, $"loop-header mode {loopHeaderMode} must fault");
                loopRes.SideResults.Should().OnlyContain(sr => !sr.Faulted);
            }

            // 6. Recovered Measure() fault on tick 1 followed by host.Step exception on tick 2 does NOT misattribute to side
            var recoveredBrains = new[]
            {
                new TestBrain("a", 0, (t, s) => t == 1 ? throw new InvalidOperationException("recovered tick 1") : new[] { (byte)t }),
                new TestBrain("b", 0, (t, s) => new[] { (byte)t })
            };
            MatchFixtureResult stickyRes = ValhallaMatchRunner.Run(
                new HostFaultProbeHost(cfg, HostFaultMode.RecoverTick1AndHostThrowTick2Step),
                fixture,
                recoveredBrains);
            stickyRes.EndReason.Should().Be(MatchEndReason.Faulted);
            stickyRes.FaultMessage.Should().Contain("tick 2 host step boom");
            stickyRes.SideResults.Should().OnlyContain(sr => !sr.Faulted);

            BenchmarkRunResult stickyTourney = ValhallaTournamentRunner.Run(
                "r3-sticky-reset", BenchmarkTrack.Eval, cfg, seeds, bots, meta,
                () => new HostFaultProbeHost(cfg, HostFaultMode.RecoverTick1AndHostThrowTick2Step),
                id => id == "a"
                    ? new TestBrain(id, 0, (t, s) => t == 1 ? throw new InvalidOperationException("recovered tick 1") : new[] { (byte)t })
                    : new TestBrain(id, 0, (t, s) => new[] { (byte)t }),
                ts, mirrors: 1);
            stickyTourney.Leaderboard.Should().OnlyContain(e => e.Status == CompetitorStatus.Faulted);
            PromotionGate.Evaluate(stickyTourney, "b", minCompletionRate: 0.0).Accepted.Should().BeFalse();

            // 7. SimTime throw when TickCount is valid (> maxRecordedTick) preserves valid TickCount
            MatchFixtureResult simThrowValidTickRes = ValhallaMatchRunner.Run(
                new HostFaultProbeHost(cfg, HostFaultMode.SimTimeThrowWithValidHigherTick),
                fixture,
                new[]
                {
                    new TestBrain("a", 0, (t, s) => new[] { (byte)t }),
                    new TestBrain("b", 0, (t, s) => new[] { (byte)t })
                },
                captureReplay: true);
            simThrowValidTickRes.EndReason.Should().Be(MatchEndReason.Faulted);
            simThrowValidTickRes.TickCount.Should().Be(5L);
            simThrowValidTickRes.Replay!.TickCount.Should().Be(5L);
        }

        [Test]
        public void R4_PromotionGate_EnforcesFixtureReplay_OntologyHex_AsymIncumbentRole_ZeroTick_AndUnseededMinLift()
        {
            var hc = HostDeterminismClass.Current();
            var roster = VerseRosterSpec.Symmetric(2, 1, "contender");
            var cfg = new VerseConfig("v1", 1, "l1", "c1", "k1", hc, roster, 1.0, 0.1,
                cpuBudgetMs: 10.0, cpuPolicy: CpuBudgetPolicy.ForfeitSide, ontologyDigest: Sha("ont"));
            var ts = new DateTimeOffset(2027, 1, 2, 2, 0, 0, TimeSpan.Zero);
            var seeds = new[] { new ScenarioSeedSpec("s1", 1), new ScenarioSeedSpec("s1", 2) };
            var bots = new[] { "inc", "cand" };
            var meta = new Dictionary<string, BotEntryMeta>(StringComparer.Ordinal)
            {
                ["inc"] = new BotEntryMeta("dsl", "s", SubmissionKind.PolicyDsl, Sha("inc"), Sha("ont")),
                ["cand"] = new BotEntryMeta("dsl", "s", SubmissionKind.PolicyDsl, Sha("cand"), Sha("ont"))
            };

            BenchmarkRunResult baseRun = ValhallaTournamentRunner.Run(
                "r4-base", BenchmarkTrack.Eval, cfg, seeds, bots, meta,
                () => new PipelineTestHost(cfg, 3, winnerBotId: "cand"),
                id => new TestBrain(id, 0, (t, s) => new[] { (byte)t }),
                ts, mirrors: 2);
            var incumbent = new ChampionSlot("v1", "l1", "dsl", "s", "inc", hc, 1, "c1", "k1", Sha("ont"), Sha("inc"), ts, "prev",
                0.0, 1200.0, 25.0, 25.0 / 3.0,
                new[] { new ChampionHistoryEntry(1, ts, null, "inc", "prev", Sha("inc"), 0.0, 1200.0, 25.0, 25.0 / 3.0) });
            PromotionGate.Evaluate(baseRun, "cand", incumbent).Accepted.Should().BeTrue();

            // 1. Forged Mu/Sigma/ConservativeScore (even when ConservativeScore == Mu - 3 * Sigma) rejected via OpenSkill replay
            LeaderboardEntry[] forgedScoreLb = baseRun.Leaderboard.Select(e => e.BotId == "cand"
                ? new LeaderboardEntry(e.BotId, e.ArchitectureId, e.StrategyId, e.SourceKind, e.SourceSha256,
                    e.Status, e.Matches, e.Wins, e.Losses, e.Draws, e.Disqualified, e.Faulted, e.DecisionCalls,
                    e.AvgCpuMs, e.MaxCpuMs, 999.0 - 3.0 * 1.0, e.Elo, 999.0, 1.0, e.RoleCounts, e.Metrics, e.OntologyDigest)
                : e).ToArray();
            PromotionVerdict forgedScoreVerdict = PromotionGate.Evaluate(
                new BenchmarkRunResult(baseRun.Metadata, forgedScoreLb, baseRun.Fixtures, baseRun.SubmissionHashesByBotId, baseRun.Warnings),
                "cand", incumbent);
            forgedScoreVerdict.Accepted.Should().BeFalse();
            forgedScoreVerdict.Reasons.Should().Contain(r => r.Contains("recomputed fixture ratings"));

            // 2. Forged Wins/Losses/Draws rejected
            LeaderboardEntry[] forgedWldLb = baseRun.Leaderboard.Select(e => e.BotId == "cand"
                ? new LeaderboardEntry(e.BotId, e.ArchitectureId, e.StrategyId, e.SourceKind, e.SourceSha256,
                    e.Status, e.Matches, e.Wins + 1, Math.Max(0, e.Losses - 1), e.Draws, e.Disqualified, e.Faulted, e.DecisionCalls,
                    e.AvgCpuMs, e.MaxCpuMs, e.ConservativeScore, e.Elo, e.Mu, e.Sigma, e.RoleCounts, e.Metrics, e.OntologyDigest)
                : e).ToArray();
            PromotionGate.Evaluate(
                new BenchmarkRunResult(baseRun.Metadata, forgedWldLb, baseRun.Fixtures, baseRun.SubmissionHashesByBotId, baseRun.Warnings),
                "cand", incumbent).Accepted.Should().BeFalse();

            // 3. Metadata.FixtureCount mismatch and FixtureIndex gap/duplicate rejected
            var badCountMeta = new BenchmarkRunMetadata("r4-bad-cnt", ts, BenchmarkTrack.Eval, cfg.VerseId, cfg.LeagueId, cfg.Revision,
                cfg.CodeRev, cfg.CatalogRev, cfg.OntologyDigest, hc, cfg.CpuBudgetMs, cfg.CpuPolicy, cfg.Roster, null,
                fixtureCount: baseRun.Fixtures.Count + 1, seedCount: 2, mirrors: 2);
            PromotionGate.Evaluate(
                new BenchmarkRunResult(badCountMeta, baseRun.Leaderboard, baseRun.Fixtures, baseRun.SubmissionHashesByBotId, baseRun.Warnings),
                "cand", incumbent).Accepted.Should().BeFalse();

            MatchFixtureResult[] dupIndexFixtures = baseRun.Fixtures.Select((f, idx) =>
                idx == 1
                    ? new MatchFixtureResult(
                        new MatchFixture(0, f.Fixture.ScenarioId, f.Fixture.Seed, f.Fixture.VariantTag, f.Fixture.Sides, f.Fixture.SideBotIds),
                        f.EndReason, f.SimTime, f.TickCount, f.FinalDigest, f.FaultMessage, f.SideResults, null)
                    : f).ToArray();
            PromotionGate.Evaluate(
                new BenchmarkRunResult(baseRun.Metadata, baseRun.Leaderboard, dupIndexFixtures, baseRun.SubmissionHashesByBotId, baseRun.Warnings),
                "cand", incumbent).Accepted.Should().BeFalse();

            // 4. SideResults[s].BotId / RoleId mismatch against Fixture rejected
            MatchFixtureResult[] swappedSideBotFixtures = baseRun.Fixtures.Select((f, idx) =>
                idx == 0
                    ? new MatchFixtureResult(
                        new MatchFixture(f.Fixture.FixtureIndex, f.Fixture.ScenarioId, f.Fixture.Seed, f.Fixture.VariantTag, f.Fixture.Sides,
                            new[] { f.Fixture.SideBotIds[1], f.Fixture.SideBotIds[0] }),
                        f.EndReason, f.SimTime, f.TickCount, f.FinalDigest, f.FaultMessage, f.SideResults, null)
                    : f).ToArray();
            PromotionGate.Evaluate(
                new BenchmarkRunResult(baseRun.Metadata, baseRun.Leaderboard, swappedSideBotFixtures, baseRun.SubmissionHashesByBotId, baseRun.Warnings),
                "cand", incumbent).Accepted.Should().BeFalse();

            // 5. Strict 64-hex lowercase SHA-256 check on OntologyDigest across models
            foreach (string badOnt in new[] { "ont-1", "   ", new string('A', 64), new string('g', 64), new string('a', 63) })
            {
                Assert.Throws<ArgumentException>(() =>
                    new VerseConfig("v1", 1, "l1", "c1", "k1", hc, roster, 1.0, 0.1, ontologyDigest: badOnt));
                Assert.Throws<ArgumentException>(() =>
                    new BotEntryMeta("dsl", "s", SubmissionKind.PolicyDsl, Sha("cand"), badOnt));
                Assert.Throws<ArgumentException>(() =>
                    new BotCandidateSpec("cand", "v1", "l1", "dsl", "s", SubmissionKind.BuiltIn, Sha("cand"), ts, ontologyDigest: badOnt));
                Assert.Throws<ArgumentException>(() =>
                    new ChampionSlot("v1", "l1", "dsl", "s", "inc", hc, 1, "c1", "k1", badOnt, Sha("inc"), ts, "prev", 0.0, 1200.0, 25.0, 25.0 / 3.0));
                Assert.Throws<ArgumentException>(() =>
                    new LeaderboardEntry("cand", "dsl", "s", SubmissionKind.BuiltIn, Sha("cand"), CompetitorStatus.Ok, 1, 1, 0, 0, 0, 0, 1, 0.1, 0.1,
                        0.0, 1200.0, 25.0, 25.0 / 3.0, new Dictionary<string, int>(StringComparer.Ordinal), new Dictionary<string, double>(StringComparer.Ordinal), badOnt));
                Assert.Throws<ArgumentException>(() =>
                    new BenchmarkRunMetadata("r", ts, BenchmarkTrack.Eval, "v1", "l1", 1, "c1", "k1", badOnt, hc, 10.0, CpuBudgetPolicy.ForfeitSide, roster, null, 1, 1, 1));
            }

            // 6. minMatchesPerRole enforced symmetrically for Incumbent on asymmetric rosters
            var asymRoster = VerseRosterSpec.Asymmetric(new SideSpec("convoy", 1), new SideSpec("raider", 1));
            var asymCfg = new VerseConfig("asym", 1, "asym", "c1", "k1", hc, asymRoster, 1.0, 0.1,
                cpuBudgetMs: 10.0, cpuPolicy: CpuBudgetPolicy.ForfeitSide, ontologyDigest: Sha("ont"));
            var asymFx0 = new MatchFixture(0, "s1", 1, "", asymRoster.Sides.ToArray(), new[] { "cand", "inc" });
            var asymFx1 = new MatchFixture(1, "s1", 2, "", asymRoster.Sides.ToArray(), new[] { "cand", "other" });
            var asymFx2 = new MatchFixture(2, "s1", 3, "", asymRoster.Sides.ToArray(), new[] { "other", "cand" });
            var asymOs = new OpenSkillEngine();
            asymOs.EnsureBot("cand");
            asymOs.EnsureBot("inc");
            asymOs.EnsureBot("other");
            asymOs.UpdateMatch(new[] { new TeamPerformance(1, new[] { "cand" }), new TeamPerformance(2, new[] { "inc" }) });
            asymOs.UpdateMatch(new[] { new TeamPerformance(1, new[] { "cand" }), new TeamPerformance(2, new[] { "other" }) });
            asymOs.UpdateMatch(new[] { new TeamPerformance(1, new[] { "cand" }), new TeamPerformance(2, new[] { "other" }) });
            var emptyM = new Dictionary<string, double>(StringComparer.Ordinal);
            var asymRun = new BenchmarkRunResult(
                new BenchmarkRunMetadata("asym-run", ts, BenchmarkTrack.Eval, "asym", "asym", 1, "c1", "k1", Sha("ont"), hc, 10.0, CpuBudgetPolicy.ForfeitSide, asymRoster, null, 3, 3, 1),
                new[]
                {
                    new LeaderboardEntry("cand", "dsl", "s", SubmissionKind.PolicyDsl, Sha("cand"), CompetitorStatus.Ok, 3, 3, 0, 0, 0, 0, 9, 0.1, 0.1,
                        asymOs.GetConservativeMu("cand"), asymOs.GetElo("cand"), asymOs.GetRating("cand").Mu, asymOs.GetRating("cand").Sigma,
                        new Dictionary<string, int>(StringComparer.Ordinal) { ["convoy"] = 2, ["raider"] = 1 }, emptyM, Sha("ont")),
                    new LeaderboardEntry("inc", "dsl", "s", SubmissionKind.PolicyDsl, Sha("inc"), CompetitorStatus.Ok, 1, 0, 1, 0, 0, 0, 3, 0.1, 0.1,
                        asymOs.GetConservativeMu("inc"), asymOs.GetElo("inc"), asymOs.GetRating("inc").Mu, asymOs.GetRating("inc").Sigma,
                        new Dictionary<string, int>(StringComparer.Ordinal) { ["raider"] = 1 }, emptyM, Sha("ont")),
                    new LeaderboardEntry("other", "b", "s", SubmissionKind.BuiltIn, Sha("other"), CompetitorStatus.Ok, 2, 0, 2, 0, 0, 0, 6, 0.1, 0.1,
                        asymOs.GetConservativeMu("other"), asymOs.GetElo("other"), asymOs.GetRating("other").Mu, asymOs.GetRating("other").Sigma,
                        new Dictionary<string, int>(StringComparer.Ordinal) { ["convoy"] = 1, ["raider"] = 1 }, emptyM)
                },
                new[]
                {
                    new MatchFixtureResult(asymFx0, MatchEndReason.Completed, 0.3, 3, 1UL, null, new[]
                    {
                        new SideMatchResult(0, "convoy", 1, "cand", 1, false, false, null, 10, 3, 0.1, emptyM),
                        new SideMatchResult(1, "raider", 1, "inc", 2, false, false, null, 10, 3, 0.1, emptyM)
                    }, null),
                    new MatchFixtureResult(asymFx1, MatchEndReason.Completed, 0.3, 3, 2UL, null, new[]
                    {
                        new SideMatchResult(0, "convoy", 1, "cand", 1, false, false, null, 10, 3, 0.1, emptyM),
                        new SideMatchResult(1, "raider", 1, "other", 2, false, false, null, 10, 3, 0.1, emptyM)
                    }, null),
                    new MatchFixtureResult(asymFx2, MatchEndReason.Completed, 0.3, 3, 3UL, null, new[]
                    {
                        new SideMatchResult(0, "convoy", 1, "other", 2, false, false, null, 10, 3, 0.1, emptyM),
                        new SideMatchResult(1, "raider", 1, "cand", 1, false, false, null, 10, 3, 0.1, emptyM)
                    }, null)
                },
                new Dictionary<string, string>(StringComparer.Ordinal) { ["cand"] = Sha("cand"), ["inc"] = Sha("inc"), ["other"] = Sha("other") },
                Array.Empty<string>());
            var asymInc = new ChampionSlot("asym", "asym", "dsl", "s", "inc", hc, 1, "c1", "k1", Sha("ont"), Sha("inc"), ts, "prev", 0.0, 1200.0, 25.0, 25.0 / 3.0,
                new[] { new ChampionHistoryEntry(1, ts, null, "inc", "prev", Sha("inc"), 0.0, 1200.0, 25.0, 25.0 / 3.0) });
            PromotionVerdict asymVerdict = PromotionGate.Evaluate(asymRun, "cand", asymInc, minMatches: 1, minMatchesPerRole: 1);
            asymVerdict.Accepted.Should().BeFalse();
            asymVerdict.Reasons.Should().Contain(r => r.Contains("Incumbent role 'convoy'"));

            // 7. Zero-tick completed fixture rejected (even when DecisionCalls > 0)
            BenchmarkRunResult zeroTickRun = ValhallaTournamentRunner.Run(
                "r4-zero-tick", BenchmarkTrack.Eval, cfg, new[] { new ScenarioSeedSpec("s1", 1) }, bots, meta,
                () => new PipelineTestHost(cfg, completeAtTick: 0, winnerBotId: "cand"),
                id => new TestBrain(id, 0, (t, s) => new[] { (byte)t }),
                ts, mirrors: 1);
            PromotionGate.Evaluate(zeroTickRun, "cand", incumbent).Accepted.Should().BeFalse();

            // 8. minLift enforced when incumbent == null and minLift > 0
            PromotionGate.Evaluate(baseRun, "cand", incumbent: null, minLift: 0.0).Accepted.Should().BeTrue();
            PromotionGate.Evaluate(baseRun, "cand", incumbent: null, minLift: 100.0).Accepted.Should().BeFalse();

            // 9. Custom OpenSkillConfig propagates into BenchmarkRunMetadata; PromotionGate rejects smuggled OpenSkillConfig unless expectedOpenSkillConfig matches
            var customOsCfg = new OpenSkillConfig(initialMu: 50.0, initialSigma: 10.0, beta: 5.0, tau: 0.05, kappa: 0.01);
            BenchmarkRunResult customOsRun = ValhallaTournamentRunner.Run(
                "r4-custom-os", BenchmarkTrack.Eval, cfg, seeds, bots, meta,
                () => new PipelineTestHost(cfg, 3, winnerBotId: "cand"),
                id => new TestBrain(id, 0, (t, s) => new[] { (byte)t }),
                ts, mirrors: 2, openSkillConfig: customOsCfg);
            customOsRun.Metadata.OpenSkillConfig.Should().Be(customOsCfg);
            PromotionGate.Evaluate(customOsRun, "cand", incumbent).Accepted.Should().BeFalse();
            PromotionGate.Evaluate(customOsRun, "cand", incumbent, expectedOpenSkillConfig: customOsCfg).Accepted.Should().BeTrue();

            var smuggledOsCfg = new OpenSkillConfig(initialMu: 1000.0, initialSigma: 1000.0);
            BenchmarkRunResult smuggledOsRun = ValhallaTournamentRunner.Run(
                "r4-smuggled-os", BenchmarkTrack.Eval, cfg, seeds, bots, meta,
                () => new PipelineTestHost(cfg, 3, winnerBotId: "cand"),
                id => new TestBrain(id, 0, (t, s) => new[] { (byte)t }),
                ts, mirrors: 2, openSkillConfig: smuggledOsCfg);
            PromotionGate.Evaluate(smuggledOsRun, "cand", incumbent: null, minLift: 10.0).Accepted.Should().BeFalse();

            // 10. Forged Elo (NaN or 999999) rejected by PromotionGate.Evaluate
            foreach (double badElo in new[] { double.NaN, 999999.0 })
            {
                LeaderboardEntry[] forgedEloLb = baseRun.Leaderboard.Select(e => e.BotId == "cand"
                    ? new LeaderboardEntry(e.BotId, e.ArchitectureId, e.StrategyId, e.SourceKind, e.SourceSha256,
                        e.Status, e.Matches, e.Wins, e.Losses, e.Draws, e.Disqualified, e.Faulted, e.DecisionCalls,
                        e.AvgCpuMs, e.MaxCpuMs, e.ConservativeScore, badElo, e.Mu, e.Sigma, e.RoleCounts, e.Metrics, e.OntologyDigest)
                    : e).ToArray();
                PromotionGate.Evaluate(
                    new BenchmarkRunResult(baseRun.Metadata, forgedEloLb, baseRun.Fixtures, baseRun.SubmissionHashesByBotId, baseRun.Warnings),
                    "cand", incumbent).Accepted.Should().BeFalse();
            }
        }

        [Test]
        public void R5_PromotionGateBypasses_ChampionValidation_TournamentPreValidation_AndMatchFaultIsolation()
        {
            var hc = HostDeterminismClass.Current();
            var roster = VerseRosterSpec.Symmetric(2, 1, "contender");
            var cfg = new VerseConfig("v1", 1, "l1", "c1", "k1", hc, roster, 1.0, 0.1,
                cpuBudgetMs: 10.0, cpuPolicy: CpuBudgetPolicy.ForfeitSide, ontologyDigest: Sha("ont"));
            var ts = new DateTimeOffset(2027, 1, 2, 4, 0, 0, TimeSpan.Zero);
            var seeds = new[] { new ScenarioSeedSpec("s1", 1), new ScenarioSeedSpec("s1", 2) };
            var bots = new[] { "inc", "cand" };
            var meta = new Dictionary<string, BotEntryMeta>(StringComparer.Ordinal)
            {
                ["inc"] = new BotEntryMeta("dsl", "s", SubmissionKind.PolicyDsl, Sha("inc"), Sha("ont")),
                ["cand"] = new BotEntryMeta("dsl", "s", SubmissionKind.PolicyDsl, Sha("cand"), Sha("ont"))
            };

            BenchmarkRunResult baseRun = ValhallaTournamentRunner.Run(
                "r5-base", BenchmarkTrack.Eval, cfg, seeds, bots, meta,
                () => new PipelineTestHost(cfg, 3, winnerBotId: "cand"),
                id => new TestBrain(id, 0, (t, s) => new[] { (byte)t }),
                ts, mirrors: 2);
            var incumbent = new ChampionSlot("v1", "l1", "dsl", "s", "inc", hc, 1, "c1", "k1", Sha("ont"), Sha("inc"), ts, "prev",
                0.0, 1200.0, 25.0, 25.0 / 3.0,
                new[] { new ChampionHistoryEntry(1, ts, null, "inc", "prev", Sha("inc"), 0.0, 1200.0, 25.0, 25.0 / 3.0) });

            // 1. Blocker 4.1: OpenSkillConfig null smuggling rejected (meta.OpenSkillConfig == null vs custom expectedOpenSkillConfig)
            var customOs = new OpenSkillConfig(initialMu: 50.0, initialSigma: 10.0);
            PromotionVerdict nullSmuggle = PromotionGate.Evaluate(baseRun, "cand", incumbent, expectedOpenSkillConfig: customOs);
            nullSmuggle.Accepted.Should().BeFalse();
            nullSmuggle.Reasons.Should().Contain(r => r.Contains("OpenSkillConfig"));

            // 2. Blocker 4.2: Zero-tick Timeout fixture rejected as HasZeroDecisionCompletedFixture AND excluded from isRated
            var zeroTimeoutFx = new MatchFixture(0, "s1", 1, "", roster.Sides.ToArray(), new[] { "cand", "inc" });
            var emptyM = new Dictionary<string, double>(StringComparer.Ordinal);
            var roleC = new Dictionary<string, int>(StringComparer.Ordinal) { ["contender"] = 2 };
            var osZeroTimeout = new OpenSkillEngine();
            osZeroTimeout.EnsureBot("cand");
            osZeroTimeout.EnsureBot("inc");
            // Only fixture 1 (TickCount > 0) would be rated if zero-tick Timeout is excluded
            osZeroTimeout.UpdateMatch(new[] { new TeamPerformance(1, new[] { "cand" }), new TeamPerformance(2, new[] { "inc" }) });
            double fx1AvgCpu = (10 * 1000.0 / Stopwatch.Frequency) / 3;
            var zeroTimeoutRun = new BenchmarkRunResult(
                new BenchmarkRunMetadata("r5-zt", ts, BenchmarkTrack.Eval, "v1", "l1", 1, "c1", "k1", Sha("ont"), hc, 10.0, CpuBudgetPolicy.ForfeitSide, roster, null, 2, 2, 1),
                new[]
                {
                    new LeaderboardEntry("cand", "dsl", "s", SubmissionKind.PolicyDsl, Sha("cand"), CompetitorStatus.Ok, 2, 1, 0, 0, 0, 0, 3, fx1AvgCpu, 0.1,
                        osZeroTimeout.GetConservativeMu("cand"), osZeroTimeout.GetElo("cand"), osZeroTimeout.GetRating("cand").Mu, osZeroTimeout.GetRating("cand").Sigma, roleC, emptyM, Sha("ont")),
                    new LeaderboardEntry("inc", "dsl", "s", SubmissionKind.PolicyDsl, Sha("inc"), CompetitorStatus.Ok, 2, 0, 1, 0, 0, 0, 3, fx1AvgCpu, 0.1,
                        osZeroTimeout.GetConservativeMu("inc"), osZeroTimeout.GetElo("inc"), osZeroTimeout.GetRating("inc").Mu, osZeroTimeout.GetRating("inc").Sigma, roleC, emptyM, Sha("ont"))
                },
                new[]
                {
                    new MatchFixtureResult(zeroTimeoutFx, MatchEndReason.Timeout, 0.0, tickCount: 0, 0UL, null, new[]
                    {
                        new SideMatchResult(0, "contender", 1, "cand", 1, false, false, null, 0, 0, 0.0, emptyM),
                        new SideMatchResult(1, "contender", 1, "inc", 2, false, false, null, 0, 0, 0.0, emptyM)
                    }, null),
                    new MatchFixtureResult(new MatchFixture(1, "s1", 2, "", roster.Sides.ToArray(), new[] { "cand", "inc" }), MatchEndReason.Completed, 0.3, tickCount: 3, 2UL, null, new[]
                    {
                        new SideMatchResult(0, "contender", 1, "cand", 1, false, false, null, 10, 3, 0.1, emptyM),
                        new SideMatchResult(1, "contender", 1, "inc", 2, false, false, null, 10, 3, 0.1, emptyM)
                    }, null)
                },
                new Dictionary<string, string>(StringComparer.Ordinal) { ["cand"] = Sha("cand"), ["inc"] = Sha("inc") },
                Array.Empty<string>());
            PromotionVerdict ztVerdict = PromotionGate.Evaluate(zeroTimeoutRun, "cand", incumbent, minCompletionRate: 0.5);
            ztVerdict.Accepted.Should().BeFalse();
            ztVerdict.Reasons.Should().Contain(r => r.Contains("0-tick"));

            // Also verify zero-tick Timeout is excluded from isRated (even if forged ratings included it)
            var osForgedBoth = new OpenSkillEngine();
            osForgedBoth.EnsureBot("cand");
            osForgedBoth.EnsureBot("inc");
            osForgedBoth.UpdateMatch(new[] { new TeamPerformance(1, new[] { "cand" }), new TeamPerformance(2, new[] { "inc" }) });
            osForgedBoth.UpdateMatch(new[] { new TeamPerformance(1, new[] { "cand" }), new TeamPerformance(2, new[] { "inc" }) });
            var forgedZeroTimeoutRun = new BenchmarkRunResult(
                zeroTimeoutRun.Metadata,
                new[]
                {
                    new LeaderboardEntry("cand", "dsl", "s", SubmissionKind.PolicyDsl, Sha("cand"), CompetitorStatus.Ok, 2, 2, 0, 0, 0, 0, 3, fx1AvgCpu, 0.1,
                        osForgedBoth.GetConservativeMu("cand"), osForgedBoth.GetElo("cand"), osForgedBoth.GetRating("cand").Mu, osForgedBoth.GetRating("cand").Sigma, roleC, emptyM, Sha("ont")),
                    new LeaderboardEntry("inc", "dsl", "s", SubmissionKind.PolicyDsl, Sha("inc"), CompetitorStatus.Ok, 2, 0, 2, 0, 0, 0, 3, fx1AvgCpu, 0.1,
                        osForgedBoth.GetConservativeMu("inc"), osForgedBoth.GetElo("inc"), osForgedBoth.GetRating("inc").Mu, osForgedBoth.GetRating("inc").Sigma, roleC, emptyM, Sha("ont"))
                },
                zeroTimeoutRun.Fixtures,
                zeroTimeoutRun.SubmissionHashesByBotId,
                Array.Empty<string>());
            PromotionGate.Evaluate(forgedZeroTimeoutRun, "cand", incumbent, minCompletionRate: 0.5)
                .Reasons.Should().Contain(r => r.Contains("recomputed fixture ratings"));

            // 3. Blocker 4.3: Side-faulted Completed fixture excluded from isRated (must not distort OpenSkill ratings)
            var osSideFaultedForged = new OpenSkillEngine();
            osSideFaultedForged.EnsureBot("cand");
            osSideFaultedForged.EnsureBot("inc");
            osSideFaultedForged.UpdateMatch(new[] { new TeamPerformance(1, new[] { "cand" }), new TeamPerformance(2, new[] { "inc" }) });
            var sideFaultedCompletedRun = new BenchmarkRunResult(
                new BenchmarkRunMetadata("r5-sf", ts, BenchmarkTrack.Eval, "v1", "l1", 1, "c1", "k1", Sha("ont"), hc, 10.0, CpuBudgetPolicy.ForfeitSide, roster, null, 1, 1, 1),
                new[]
                {
                    new LeaderboardEntry("cand", "dsl", "s", SubmissionKind.PolicyDsl, Sha("cand"), CompetitorStatus.Ok, 1, 1, 0, 0, 0, 0, 3, fx1AvgCpu, 0.1,
                        osSideFaultedForged.GetConservativeMu("cand"), osSideFaultedForged.GetElo("cand"), osSideFaultedForged.GetRating("cand").Mu, osSideFaultedForged.GetRating("cand").Sigma,
                        new Dictionary<string, int>(StringComparer.Ordinal) { ["contender"] = 1 }, emptyM, Sha("ont")),
                    new LeaderboardEntry("inc", "dsl", "s", SubmissionKind.PolicyDsl, Sha("inc"), CompetitorStatus.Ok, 1, 0, 1, 0, 0, 1, 3, fx1AvgCpu, 0.1,
                        osSideFaultedForged.GetConservativeMu("inc"), osSideFaultedForged.GetElo("inc"), osSideFaultedForged.GetRating("inc").Mu, osSideFaultedForged.GetRating("inc").Sigma,
                        new Dictionary<string, int>(StringComparer.Ordinal) { ["contender"] = 1 }, emptyM, Sha("ont"))
                },
                new[]
                {
                    new MatchFixtureResult(new MatchFixture(0, "s1", 1, "", roster.Sides.ToArray(), new[] { "cand", "inc" }), MatchEndReason.Completed, 0.3, 3, 1UL, null, new[]
                    {
                        new SideMatchResult(0, "contender", 1, "cand", 1, false, false, null, 10, 3, 0.1, emptyM),
                        new SideMatchResult(1, "contender", 1, "inc", 2, false, faulted: true, "boom", 10, 3, 0.1, emptyM)
                    }, null)
                },
                new Dictionary<string, string>(StringComparer.Ordinal) { ["cand"] = Sha("cand"), ["inc"] = Sha("inc") },
                Array.Empty<string>());
            PromotionVerdict sfVerdict = PromotionGate.Evaluate(sideFaultedCompletedRun, "cand", incumbent);
            sfVerdict.Accepted.Should().BeFalse();
            sfVerdict.Reasons.Should().Contain(r => r.Contains("recomputed fixture ratings"));

            // 4. Blocker 4.4: postWarmupAvgCpuMs > CpuBudgetMs rejected AND forged AvgCpuMs/MaxCpuMs rejected
            long overBudgetTicks = (long)(Stopwatch.Frequency * 0.05); // 50 ms per call > 10 ms budget
            double overAvgMs = (overBudgetTicks * 1000.0 / Stopwatch.Frequency) / 3;
            var overBudgetRun = new BenchmarkRunResult(
                new BenchmarkRunMetadata("r5-overcpu", ts, BenchmarkTrack.Eval, "v1", "l1", 1, "c1", "k1", Sha("ont"), hc, 10.0, CpuBudgetPolicy.ForfeitSide, roster, null, 1, 1, 1),
                new[]
                {
                    new LeaderboardEntry("cand", "dsl", "s", SubmissionKind.PolicyDsl, Sha("cand"), CompetitorStatus.Ok, 1, 1, 0, 0, 0, 0, 3, overAvgMs, overAvgMs,
                        osSideFaultedForged.GetConservativeMu("cand"), osSideFaultedForged.GetElo("cand"), osSideFaultedForged.GetRating("cand").Mu, osSideFaultedForged.GetRating("cand").Sigma,
                        new Dictionary<string, int>(StringComparer.Ordinal) { ["contender"] = 1 }, emptyM, Sha("ont")),
                    new LeaderboardEntry("inc", "dsl", "s", SubmissionKind.PolicyDsl, Sha("inc"), CompetitorStatus.Ok, 1, 0, 1, 0, 0, 0, 3, fx1AvgCpu, 0.1,
                        osSideFaultedForged.GetConservativeMu("inc"), osSideFaultedForged.GetElo("inc"), osSideFaultedForged.GetRating("inc").Mu, osSideFaultedForged.GetRating("inc").Sigma,
                        new Dictionary<string, int>(StringComparer.Ordinal) { ["contender"] = 1 }, emptyM, Sha("ont"))
                },
                new[]
                {
                    new MatchFixtureResult(new MatchFixture(0, "s1", 1, "", roster.Sides.ToArray(), new[] { "cand", "inc" }), MatchEndReason.Completed, 0.3, 3, 1UL, null, new[]
                    {
                        new SideMatchResult(0, "contender", 1, "cand", 1, false, false, null, overBudgetTicks, 3, overAvgMs, emptyM),
                        new SideMatchResult(1, "contender", 1, "inc", 2, false, false, null, 10, 3, 0.1, emptyM)
                    }, null)
                },
                new Dictionary<string, string>(StringComparer.Ordinal) { ["cand"] = Sha("cand"), ["inc"] = Sha("inc") },
                Array.Empty<string>());
            PromotionVerdict overCpuVerdict = PromotionGate.Evaluate(overBudgetRun, "cand", incumbent);
            overCpuVerdict.Accepted.Should().BeFalse();
            overCpuVerdict.Reasons.Should().Contain(r => r.Contains("post-warmup AvgCpuMs"));

            LeaderboardEntry[] forgedCpuLb = baseRun.Leaderboard.Select(e => e.BotId == "cand"
                ? new LeaderboardEntry(e.BotId, e.ArchitectureId, e.StrategyId, e.SourceKind, e.SourceSha256,
                    e.Status, e.Matches, e.Wins, e.Losses, e.Draws, e.Disqualified, e.Faulted, e.DecisionCalls,
                    avgCpuMs: 99.9, maxCpuMs: 199.9, e.ConservativeScore, e.Elo, e.Mu, e.Sigma, e.RoleCounts, e.Metrics, e.OntologyDigest)
                : e).ToArray();
            PromotionVerdict forgedCpuVerdict = PromotionGate.Evaluate(
                new BenchmarkRunResult(baseRun.Metadata, forgedCpuLb, baseRun.Fixtures, baseRun.SubmissionHashesByBotId, baseRun.Warnings),
                "cand", incumbent);
            forgedCpuVerdict.Accepted.Should().BeFalse();
            forgedCpuVerdict.Reasons.Should().Contain(r => r.Contains("CPU telemetry"));

            // 5. Blocker 3: ChampionHistoryEntry & ChampionSlot invariants
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                new ChampionHistoryEntry(1, ts, null, "b", "r", Sha("b"), 0.0, 1200.0, 25.0, 0.0));
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                new ChampionHistoryEntry(1, ts, null, "b", "r", Sha("b"), double.NaN, 1200.0, 25.0, 8.0));
            Assert.Throws<ArgumentException>(() =>
                new ChampionHistoryEntry(1, ts, null, "b", "r", Sha("b"), 99.0, 1200.0, 25.0, 8.0));
            Assert.Throws<ArgumentException>(() =>
                new ChampionSlot("v1", "l1", "dsl", "s", "b", hc, 1, "c1", "k1", Sha("ont"), Sha("b"), ts, "r", 99.0, 1200.0, 25.0, 8.0));

            var h1 = new ChampionHistoryEntry(2, ts, null, "b1", "r1", Sha("b1"), 1.0, 1200.0, 25.0, 8.0);
            var h2Same = new ChampionHistoryEntry(2, ts, null, "b2", "r2", Sha("b2"), 1.0, 1200.0, 25.0, 8.0);
            var h2Lower = new ChampionHistoryEntry(1, ts, null, "b2", "r2", Sha("b2"), 1.0, 1200.0, 25.0, 8.0);
            Assert.Throws<ArgumentException>(() =>
                new ChampionSlot("v1", "l1", "dsl", "s", "b", hc, 1, "c1", "k1", Sha("ont"), Sha("b"), ts, "r", 1.0, 1200.0, 25.0, 8.0, new[] { h1, h2Same }));
            Assert.Throws<ArgumentException>(() =>
                new ChampionSlot("v1", "l1", "dsl", "s", "b", hc, 1, "c1", "k1", Sha("ont"), Sha("b"), ts, "r", 1.0, 1200.0, 25.0, 8.0, new[] { h1, h2Lower }));

            // 6. High Friction: ValhallaTournamentRunner validates openSkillConfig BEFORE calling hostFactory/brainFactory
            int hostsCreated = 0;
            int brainsCreated = 0;
            var badOs = new OpenSkillConfig(initialSigma: -1.0);
            Assert.Throws<ArgumentException>(() => ValhallaTournamentRunner.Run(
                "r5-bad-os", BenchmarkTrack.Quick, cfg, seeds, bots, meta,
                () => { Interlocked.Increment(ref hostsCreated); return new PipelineTestHost(cfg, 2); },
                id => { Interlocked.Increment(ref brainsCreated); return new TestBrain(id, 0, (t, s) => new[] { (byte)t }); },
                ts, openSkillConfig: badOs));
            hostsCreated.Should().Be(0);
            brainsCreated.Should().Be(0);

            // 7. High Friction: ValhallaMatchRunner isolates bad replay event ticks / side IDs AND clears _faultedSide across caught side faults on the same step
            var fxSingle = new MatchFixture(0, "s1", 1, "", roster.Sides.ToArray(), new[] { "inc", "cand" });
            foreach (HostFaultMode replayBadMode in new[] { HostFaultMode.BadReplayEventTick, HostFaultMode.BadReplaySideId })
            {
                MatchFixtureResult badReplayRes = ValhallaMatchRunner.Run(
                    new HostFaultProbeHost(cfg, replayBadMode),
                    fxSingle,
                    new[] { new TestBrain("inc", 0, (t, s) => new[] { (byte)t }), new TestBrain("cand", 0, (t, s) => new[] { (byte)t }) },
                    captureReplay: true);
                badReplayRes.EndReason.Should().Be(MatchEndReason.Faulted);
                badReplayRes.Replay.Should().BeNull();
                badReplayRes.SideResults.Should().OnlyContain(sr => !sr.Faulted);
            }

            MatchFixtureResult sameStepRes = ValhallaMatchRunner.Run(
                new HostFaultProbeHost(cfg, HostFaultMode.RecoverSide0AndHostThrowSameStep),
                fxSingle,
                new[]
                {
                    new TestBrain("inc", 0, (t, s) => throw new InvalidOperationException("side0 caught boom")),
                    new TestBrain("cand", 0, (t, s) => new[] { (byte)t })
                });
            sameStepRes.EndReason.Should().Be(MatchEndReason.Faulted);
            sameStepRes.FaultMessage.Should().Contain("same step host boom");
            sameStepRes.SideResults.Should().OnlyContain(sr => !sr.Faulted);

            // 8. R5 Soul Blocking #1: SideMatchResult & PromotionGate reject forged PostWarmupDecision* telemetry & long overflow
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                new SideMatchResult(0, "contender", 1, "cand", 1, false, false, null, 100, 3, 0.1, emptyM,
                    postWarmupDecisionStopwatchTicks: 101, postWarmupDecisionCalls: 3));
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                new SideMatchResult(0, "contender", 1, "cand", 1, false, false, null, 100, 3, 0.1, emptyM,
                    postWarmupDecisionStopwatchTicks: 50, postWarmupDecisionCalls: 4));

            // Forged PostWarmupDecisionStopwatchTicks=0 with CpuWarmupCalls=0 & over-budget total ticks rejected by PromotionGate
            var forgedZeroPostTicksRun = new BenchmarkRunResult(
                new BenchmarkRunMetadata("r5-zero-post-ticks", ts, BenchmarkTrack.Eval, "v1", "l1", 1, "c1", "k1", Sha("ont"), hc, 10.0, CpuBudgetPolicy.ForfeitSide, roster, null, 1, 1, 1, cpuWarmupCalls: 0),
                overBudgetRun.Leaderboard,
                new[]
                {
                    new MatchFixtureResult(new MatchFixture(0, "s1", 1, "", roster.Sides.ToArray(), new[] { "cand", "inc" }), MatchEndReason.Completed, 0.3, 3, 1UL, null, new[]
                    {
                        new SideMatchResult(0, "contender", 1, "cand", 1, false, false, null, overBudgetTicks, 3, overAvgMs, emptyM,
                            postWarmupDecisionStopwatchTicks: 0, postWarmupDecisionCalls: 3),
                        new SideMatchResult(1, "contender", 1, "inc", 2, false, false, null, 10, 3, 0.1, emptyM)
                    }, null)
                },
                overBudgetRun.SubmissionHashesByBotId,
                Array.Empty<string>());
            PromotionVerdict zeroPostTicksVerdict = PromotionGate.Evaluate(forgedZeroPostTicksRun, "cand", incumbent);
            zeroPostTicksVerdict.Accepted.Should().BeFalse();
            zeroPostTicksVerdict.Reasons.Should().Contain(r => r.Contains("CpuWarmupCalls == 0"));

            // Forged PostWarmupDecisionCalls > DecisionCalls - CpuWarmupCalls rejected when CpuWarmupCalls > 0
            var forgedWarmupCountRun = new BenchmarkRunResult(
                new BenchmarkRunMetadata("r5-bad-warmup-cnt", ts, BenchmarkTrack.Eval, "v1", "l1", 1, "c1", "k1", Sha("ont"), hc, 10.0, CpuBudgetPolicy.ForfeitSide, roster, null, 1, 1, 1, cpuWarmupCalls: 1),
                new[]
                {
                    new LeaderboardEntry("cand", "dsl", "s", SubmissionKind.PolicyDsl, Sha("cand"), CompetitorStatus.Ok, 1, 1, 0, 0, 0, 0, 3, fx1AvgCpu, 0.1,
                        osSideFaultedForged.GetConservativeMu("cand"), osSideFaultedForged.GetElo("cand"), osSideFaultedForged.GetRating("cand").Mu, osSideFaultedForged.GetRating("cand").Sigma,
                        new Dictionary<string, int>(StringComparer.Ordinal) { ["contender"] = 1 }, emptyM, Sha("ont")),
                    new LeaderboardEntry("inc", "dsl", "s", SubmissionKind.PolicyDsl, Sha("inc"), CompetitorStatus.Ok, 1, 0, 1, 0, 0, 0, 3, fx1AvgCpu, 0.1,
                        osSideFaultedForged.GetConservativeMu("inc"), osSideFaultedForged.GetElo("inc"), osSideFaultedForged.GetRating("inc").Mu, osSideFaultedForged.GetRating("inc").Sigma,
                        new Dictionary<string, int>(StringComparer.Ordinal) { ["contender"] = 1 }, emptyM, Sha("ont"))
                },
                new[]
                {
                    new MatchFixtureResult(new MatchFixture(0, "s1", 1, "", roster.Sides.ToArray(), new[] { "cand", "inc" }), MatchEndReason.Completed, 0.3, 3, 1UL, null, new[]
                    {
                        new SideMatchResult(0, "contender", 1, "cand", 1, false, false, null, 10, 3, 0.1, emptyM,
                            postWarmupDecisionStopwatchTicks: 10, postWarmupDecisionCalls: 3),
                        new SideMatchResult(1, "contender", 1, "inc", 2, false, false, null, 10, 3, 0.1, emptyM,
                            postWarmupDecisionStopwatchTicks: 5, postWarmupDecisionCalls: 2)
                    }, null)
                },
                overBudgetRun.SubmissionHashesByBotId,
                Array.Empty<string>());
            PromotionVerdict badWarmupCntVerdict = PromotionGate.Evaluate(forgedWarmupCountRun, "cand", incumbent, maxCpuWarmupCalls: 1);
            badWarmupCntVerdict.Accepted.Should().BeFalse();
            badWarmupCntVerdict.Reasons.Should().Contain(r => r.Contains("DecisionCalls - CpuWarmupCalls"));

            // long.MaxValue tick accumulation overflow rejected cleanly instead of wrapping negative
            var overflowRun = new BenchmarkRunResult(
                new BenchmarkRunMetadata("r5-overflow", ts, BenchmarkTrack.Eval, "v1", "l1", 1, "c1", "k1", Sha("ont"), hc, 10.0, CpuBudgetPolicy.ForfeitSide, roster, null, 2, 2, 1),
                new[]
                {
                    new LeaderboardEntry("cand", "dsl", "s", SubmissionKind.PolicyDsl, Sha("cand"), CompetitorStatus.Ok, 2, 2, 0, 0, 0, 0, 6, fx1AvgCpu, 0.1,
                        osForgedBoth.GetConservativeMu("cand"), osForgedBoth.GetElo("cand"), osForgedBoth.GetRating("cand").Mu, osForgedBoth.GetRating("cand").Sigma, roleC, emptyM, Sha("ont")),
                    new LeaderboardEntry("inc", "dsl", "s", SubmissionKind.PolicyDsl, Sha("inc"), CompetitorStatus.Ok, 2, 0, 2, 0, 0, 0, 6, fx1AvgCpu, 0.1,
                        osForgedBoth.GetConservativeMu("inc"), osForgedBoth.GetElo("inc"), osForgedBoth.GetRating("inc").Mu, osForgedBoth.GetRating("inc").Sigma, roleC, emptyM, Sha("ont"))
                },
                new[]
                {
                    new MatchFixtureResult(new MatchFixture(0, "s1", 1, "", roster.Sides.ToArray(), new[] { "cand", "inc" }), MatchEndReason.Completed, 0.3, 3, 1UL, null, new[]
                    {
                        new SideMatchResult(0, "contender", 1, "cand", 1, false, false, null, long.MaxValue, 3, 0.1, emptyM),
                        new SideMatchResult(1, "contender", 1, "inc", 2, false, false, null, 10, 3, 0.1, emptyM)
                    }, null),
                    new MatchFixtureResult(new MatchFixture(1, "s1", 2, "", roster.Sides.ToArray(), new[] { "cand", "inc" }), MatchEndReason.Completed, 0.3, 3, 2UL, null, new[]
                    {
                        new SideMatchResult(0, "contender", 1, "cand", 1, false, false, null, 100, 3, 0.1, emptyM),
                        new SideMatchResult(1, "contender", 1, "inc", 2, false, false, null, 10, 3, 0.1, emptyM)
                    }, null)
                },
                overBudgetRun.SubmissionHashesByBotId,
                Array.Empty<string>());
            PromotionVerdict overflowVerdict = PromotionGate.Evaluate(overflowRun, "cand", incumbent);
            overflowVerdict.Accepted.Should().BeFalse();
            overflowVerdict.Reasons.Should().Contain(r => r.Contains("overflow"));
        }

        [Test]
        public void R6_PromotionGate_RejectsSingleCpuSpike_GhostParticipant_AndUnderReportedPostWarmupCalls()
        {
            var ts = new DateTimeOffset(2027, 1, 2, 10, 0, 0, TimeSpan.Zero);
            var hc = HostDeterminismClass.Parse("net10-win-x64");
            var roster = VerseRosterSpec.Symmetric(2);
            var emptyM = new Dictionary<string, double>(StringComparer.Ordinal);
            var role1 = new Dictionary<string, int>(StringComparer.Ordinal) { ["contender"] = 1 };

            var os = new OpenSkillEngine();
            os.EnsureBot("cand");
            os.EnsureBot("inc");
            os.UpdateMatch(new[] { new TeamPerformance(1, new[] { "cand" }), new TeamPerformance(2, new[] { "inc" }) });

            double avgMs = (10 * 1000.0 / Stopwatch.Frequency) / 3;
            var hashes = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["cand"] = Sha("cand"),
                ["inc"] = Sha("inc")
            };
            var incumbent = new ChampionSlot(
                "v1", "l1", "dsl", "s", "inc", hc, 1, "c1", "k1", Sha("ont"), Sha("inc"),
                ts, "prev", os.GetConservativeMu("inc"), os.GetElo("inc"), os.GetRating("inc").Mu, os.GetRating("inc").Sigma);

            // 1. Single CPU spike (MaxDecisionMs > CpuBudgetMs + 1e-6) with CpuWarmupCalls==0 && CpuConsecutiveViolationsToForfeit==1
            var spikeRun = new BenchmarkRunResult(
                new BenchmarkRunMetadata("r6-spike", ts, BenchmarkTrack.Eval, "v1", "l1", 1, "c1", "k1", Sha("ont"), hc, 10.0, CpuBudgetPolicy.ForfeitSide, roster, null, 1, 1, 1, cpuWarmupCalls: 0, cpuConsecutiveViolationsToForfeit: 1),
                new[]
                {
                    new LeaderboardEntry("cand", "dsl", "s", SubmissionKind.PolicyDsl, Sha("cand"), CompetitorStatus.Ok, 1, 1, 0, 0, 0, 0, 3, avgMs, 25.0,
                        os.GetConservativeMu("cand"), os.GetElo("cand"), os.GetRating("cand").Mu, os.GetRating("cand").Sigma, role1, emptyM, Sha("ont")),
                    new LeaderboardEntry("inc", "dsl", "s", SubmissionKind.PolicyDsl, Sha("inc"), CompetitorStatus.Ok, 1, 0, 1, 0, 0, 0, 3, avgMs, 0.2,
                        os.GetConservativeMu("inc"), os.GetElo("inc"), os.GetRating("inc").Mu, os.GetRating("inc").Sigma, role1, emptyM, Sha("ont"))
                },
                new[]
                {
                    new MatchFixtureResult(new MatchFixture(0, "s1", 1, "", roster.Sides.ToArray(), new[] { "cand", "inc" }), MatchEndReason.Completed, 0.3, 3, 1UL, null, new[]
                    {
                        new SideMatchResult(0, "contender", 1, "cand", 1, false, false, null, 10, 3, 25.0, emptyM),
                        new SideMatchResult(1, "contender", 1, "inc", 2, false, false, null, 10, 3, 0.2, emptyM)
                    }, null)
                },
                hashes,
                Array.Empty<string>());
            PromotionVerdict spikeVerdict = PromotionGate.Evaluate(spikeRun, "cand", incumbent);
            spikeVerdict.Accepted.Should().BeFalse();
            spikeVerdict.Reasons.Should().Contain(r => r.Contains("MaxDecisionMs"));

            // 2. Ghost third participant in Fixtures missing from Leaderboard and SubmissionHashesByBotId
            var osGhost = new OpenSkillEngine();
            osGhost.EnsureBot("cand");
            osGhost.EnsureBot("inc");
            osGhost.UpdateMatch(new[] { new TeamPerformance(1, new[] { "cand" }), new TeamPerformance(2, new[] { "inc" }) });
            osGhost.UpdateMatch(new[] { new TeamPerformance(1, new[] { "cand" }), new TeamPerformance(2, new[] { "ghost" }) });
            var role2 = new Dictionary<string, int>(StringComparer.Ordinal) { ["contender"] = 2 };
            var ghostRun = new BenchmarkRunResult(
                new BenchmarkRunMetadata("r6-ghost", ts, BenchmarkTrack.Eval, "v1", "l1", 1, "c1", "k1", Sha("ont"), hc, 10.0, CpuBudgetPolicy.ForfeitSide, roster, null, 2, 2, 1),
                new[]
                {
                    new LeaderboardEntry("cand", "dsl", "s", SubmissionKind.PolicyDsl, Sha("cand"), CompetitorStatus.Ok, 2, 2, 0, 0, 0, 0, 6, avgMs, 0.2,
                        osGhost.GetConservativeMu("cand"), osGhost.GetElo("cand"), osGhost.GetRating("cand").Mu, osGhost.GetRating("cand").Sigma, role2, emptyM, Sha("ont")),
                    new LeaderboardEntry("inc", "dsl", "s", SubmissionKind.PolicyDsl, Sha("inc"), CompetitorStatus.Ok, 1, 0, 1, 0, 0, 0, 3, avgMs, 0.2,
                        osGhost.GetConservativeMu("inc"), osGhost.GetElo("inc"), osGhost.GetRating("inc").Mu, osGhost.GetRating("inc").Sigma, role1, emptyM, Sha("ont"))
                },
                new[]
                {
                    new MatchFixtureResult(new MatchFixture(0, "s1", 1, "", roster.Sides.ToArray(), new[] { "cand", "inc" }), MatchEndReason.Completed, 0.3, 3, 1UL, null, new[]
                    {
                        new SideMatchResult(0, "contender", 1, "cand", 1, false, false, null, 10, 3, 0.2, emptyM),
                        new SideMatchResult(1, "contender", 1, "inc", 2, false, false, null, 10, 3, 0.2, emptyM)
                    }, null),
                    new MatchFixtureResult(new MatchFixture(1, "s1", 2, "", roster.Sides.ToArray(), new[] { "cand", "ghost" }), MatchEndReason.Completed, 0.3, 3, 2UL, null, new[]
                    {
                        new SideMatchResult(0, "contender", 1, "cand", 1, false, false, null, 10, 3, 0.2, emptyM),
                        new SideMatchResult(1, "contender", 1, "ghost", 2, false, false, null, 10, 3, 0.2, emptyM)
                    }, null)
                },
                hashes,
                Array.Empty<string>());
            PromotionVerdict ghostVerdict = PromotionGate.Evaluate(ghostRun, "cand", incumbent, minMatches: 1, minMatchesPerRole: 1);
            ghostVerdict.Accepted.Should().BeFalse();
            ghostVerdict.Reasons.Should().Contain(r => r.Contains("ghost") && r.Contains("Leaderboard"));
            ghostVerdict.Reasons.Should().Contain(r => r.Contains("ghost") && r.Contains("SubmissionHashesByBotId"));

            // 3. Under-reported PostWarmupDecisionCalls < DecisionCalls - CpuWarmupCalls when CpuWarmupCalls > 0
            var underWarmupRun = new BenchmarkRunResult(
                new BenchmarkRunMetadata("r6-under-pw", ts, BenchmarkTrack.Eval, "v1", "l1", 1, "c1", "k1", Sha("ont"), hc, 10.0, CpuBudgetPolicy.ForfeitSide, roster, null, 1, 1, 1, cpuWarmupCalls: 1),
                new[]
                {
                    new LeaderboardEntry("cand", "dsl", "s", SubmissionKind.PolicyDsl, Sha("cand"), CompetitorStatus.Ok, 1, 1, 0, 0, 0, 0, 3, avgMs, 0.2,
                        os.GetConservativeMu("cand"), os.GetElo("cand"), os.GetRating("cand").Mu, os.GetRating("cand").Sigma, role1, emptyM, Sha("ont")),
                    new LeaderboardEntry("inc", "dsl", "s", SubmissionKind.PolicyDsl, Sha("inc"), CompetitorStatus.Ok, 1, 0, 1, 0, 0, 0, 3, avgMs, 0.2,
                        os.GetConservativeMu("inc"), os.GetElo("inc"), os.GetRating("inc").Mu, os.GetRating("inc").Sigma, role1, emptyM, Sha("ont"))
                },
                new[]
                {
                    new MatchFixtureResult(new MatchFixture(0, "s1", 1, "", roster.Sides.ToArray(), new[] { "cand", "inc" }), MatchEndReason.Completed, 0.3, 3, 1UL, null, new[]
                    {
                        new SideMatchResult(0, "contender", 1, "cand", 1, false, false, null, 10, 3, 0.2, emptyM,
                            postWarmupDecisionStopwatchTicks: 5, postWarmupDecisionCalls: 1),
                        new SideMatchResult(1, "contender", 1, "inc", 2, false, false, null, 10, 3, 0.2, emptyM,
                            postWarmupDecisionStopwatchTicks: 5, postWarmupDecisionCalls: 2)
                    }, null)
                },
                hashes,
                Array.Empty<string>());
            PromotionVerdict underPwVerdict = PromotionGate.Evaluate(underWarmupRun, "cand", incumbent, maxCpuWarmupCalls: 1);
            underPwVerdict.Accepted.Should().BeFalse();
            underPwVerdict.Reasons.Should().Contain(r => r.Contains("DecisionCalls - CpuWarmupCalls"));
        }

        private enum HostFaultMode
        {
            None,
            ReadMetricsThrow,
            SimTimeThrow,
            TickCountThrow,
            ComputeDigestThrow,
            DrainCommandsThrow,
            InitRogueOce,
            StepRogueOce,
            DrainCommandsRogueOce,
            ComputeDigestRogueOce,
            GetPlacementsRogueOce,
            ReadMetricsRogueOce,
            SimTimeRogueOce,
            IsCompletedThrow,
            IsCompletedRogueOce,
            LoopHeaderTickCountThrow,
            LoopHeaderTickCountRogueOce,
            RecoverTick1AndHostThrowTick2Step,
            SimTimeThrowWithValidHigherTick,
            BadReplayEventTick,
            BadReplaySideId,
            RecoverSide0AndHostThrowSameStep
        }

        private sealed class HostFaultProbeHost : IVerseHost<TestBrain>
        {
            private readonly HostFaultMode _mode;
            private IReadOnlyList<TestBrain> _brains = Array.Empty<TestBrain>();
            private long _tick;
            private bool _placementsRead;

            public HostFaultProbeHost(VerseConfig config, HostFaultMode mode)
            {
                Config = config;
                _mode = mode;
            }

            public VerseConfig Config { get; }
            public bool IsCompleted
            {
                get
                {
                    if (_mode == HostFaultMode.IsCompletedThrow) throw new InvalidOperationException("IsCompleted boom");
                    if (_mode == HostFaultMode.IsCompletedRogueOce) throw new OperationCanceledException();
                    return _tick >= 2;
                }
            }
            public double SimTime
            {
                get
                {
                    if (_mode == HostFaultMode.SimTimeThrow || _mode == HostFaultMode.SimTimeThrowWithValidHigherTick) throw new InvalidOperationException("SimTime boom");
                    if (_mode == HostFaultMode.SimTimeRogueOce) throw new OperationCanceledException();
                    return _tick * Config.FixedDt;
                }
            }
            public long TickCount
            {
                get
                {
                    if (_mode == HostFaultMode.TickCountThrow && _placementsRead) throw new InvalidOperationException("TickCount boom");
                    if (_mode == HostFaultMode.LoopHeaderTickCountThrow) throw new InvalidOperationException("Loop TickCount boom");
                    if (_mode == HostFaultMode.LoopHeaderTickCountRogueOce) throw new OperationCanceledException();
                    if (_mode == HostFaultMode.SimTimeThrowWithValidHigherTick && _placementsRead) return 5L;
                    return _tick;
                }
            }

            public void InitializeForFixture(MatchFixture fixture, IReadOnlyList<TestBrain> sideBrains)
            {
                if (_mode == HostFaultMode.InitRogueOce) throw new OperationCanceledException();
                _brains = sideBrains;
                _tick = 0;
                _placementsRead = false;
            }

            public void Step(double fixedDt, SlotDecisionMeter? decisionMeter = null)
            {
                if (_mode == HostFaultMode.StepRogueOce) throw new OperationCanceledException();
                _tick++;
                if (_mode == HostFaultMode.RecoverTick1AndHostThrowTick2Step && _tick == 2)
                {
                    throw new InvalidOperationException("tick 2 host step boom");
                }
                if (_mode == HostFaultMode.RecoverSide0AndHostThrowSameStep)
                {
                    try
                    {
                        if (decisionMeter != null) decisionMeter.Measure(0, () => _brains[0].Decide(_tick, 0));
                        else _brains[0].Decide(_tick, 0);
                    }
                    catch (InvalidOperationException)
                    {
                        // host caught side 0 exception
                    }
                    if (decisionMeter != null) decisionMeter.Measure(1, () => _brains[1].Decide(_tick, 1));
                    else _brains[1].Decide(_tick, 1);
                    throw new InvalidOperationException("same step host boom");
                }
                for (int s = 0; s < _brains.Count; s++)
                {
                    int captured = s;
                    if (_mode == HostFaultMode.RecoverTick1AndHostThrowTick2Step && _tick == 1)
                    {
                        try
                        {
                            if (decisionMeter != null) decisionMeter.Measure(s, () => _brains[captured].Decide(_tick, captured));
                            else _brains[s].Decide(_tick, s);
                        }
                        catch (InvalidOperationException)
                        {
                            // host swallows & recovers from side decision exception on tick 1
                        }
                        continue;
                    }
                    if (decisionMeter != null) decisionMeter.Measure(s, () => _brains[captured].Decide(_tick, captured));
                    else _brains[s].Decide(_tick, s);
                }
            }

            public void OnSideForfeited(int sideId) { }

            public IReadOnlyList<int> GetPlacements()
            {
                if (_mode == HostFaultMode.GetPlacementsRogueOce) throw new OperationCanceledException();
                _placementsRead = true;
                return new[] { 1, 2 };
            }

            public ulong ComputeStateDigest()
            {
                if (_mode == HostFaultMode.ComputeDigestThrow && _tick >= 2) throw new InvalidOperationException("Digest boom");
                if (_mode == HostFaultMode.ComputeDigestRogueOce) throw new OperationCanceledException();
                return (ulong)_tick;
            }

            public IReadOnlyDictionary<string, double> ReadMetrics(int sideId)
            {
                if (_mode == HostFaultMode.ReadMetricsThrow) throw new InvalidOperationException("ReadMetrics boom");
                if (_mode == HostFaultMode.ReadMetricsRogueOce) throw new OperationCanceledException();
                return new Dictionary<string, double>(StringComparer.Ordinal);
            }

            public IReadOnlyList<RecordedSideCommand> DrainRecordedCommands()
            {
                if (_mode == HostFaultMode.DrainCommandsThrow && _tick >= 2) throw new InvalidOperationException("Drain boom");
                if (_mode == HostFaultMode.DrainCommandsRogueOce) throw new OperationCanceledException();
                if (_mode == HostFaultMode.BadReplaySideId) return new[] { new RecordedSideCommand(99, new byte[] { 1 }) };
                return new[] { new RecordedSideCommand(0, new byte[] { 1 }) };
            }

            public IReadOnlyList<RecordedSystemEvent> DrainSystemEvents()
            {
                if (_mode == HostFaultMode.BadReplayEventTick && _tick >= 2)
                {
                    return new[]
                    {
                        new RecordedSystemEvent(2L, RecordedSystemEventKind.HostDiagnostic, Array.Empty<byte>()),
                        new RecordedSystemEvent(1L, RecordedSystemEventKind.HostDiagnostic, Array.Empty<byte>())
                    };
                }
                return Array.Empty<RecordedSystemEvent>();
            }
        }

        private sealed class StreamingOversizeEnvelopeStream : Stream
        {
            private readonly byte[] _prefix;
            private readonly byte[] _frameHeader;
            private readonly int _payloadSize = ValhallaReplayEnvelope.MaxPayloadBytes;
            private int _prefixPos;
            private int _frameIdx;
            private int _framePos;
            private const int TotalFrames = 6; // 6 * 16 MiB = 96 MiB > MaxNonSeekableEnvelopeBytes (64 MiB)

            public StreamingOversizeEnvelopeStream(VerseConfig cfg)
            {
                using (var ms = new MemoryStream())
                using (var bw = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true))
                {
                    bw.Write(ValhallaReplayEnvelope.BinaryMagic);
                    bw.Write(ValhallaReplayEnvelope.FormatVersion);
                    bw.Write(cfg.VerseId);
                    bw.Write(cfg.Revision);
                    bw.Write(cfg.LeagueId);
                    bw.Write(cfg.CodeRev);
                    bw.Write(cfg.CatalogRev);
                    bw.Write(cfg.OntologyDigest);
                    bw.Write("s1");
                    bw.Write(1);
                    bw.Write("");
                    bw.Write(cfg.HostClass.ToString());
                    bw.Write((int)MatchEndReason.Completed);
                    bw.Write(cfg.MaxSimSeconds);
                    bw.Write(0.2);
                    bw.Write(2L);
                    bw.Write(cfg.FixedDt);
                    bw.Write(cfg.CpuBudgetMs);
                    bw.Write((int)cfg.CpuPolicy);
                    bw.Write(2);
                    bw.Write("contender");
                    bw.Write(1);
                    bw.Write("contender");
                    bw.Write(1);
                    bw.Write("a");
                    bw.Write("b");
                    bw.Write(0);
                    bw.Write(TotalFrames);
                    bw.Flush();
                    _prefix = ms.ToArray();
                }

                using (var ms = new MemoryStream(16))
                using (var bw = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true))
                {
                    bw.Write(1L);
                    bw.Write(0);
                    bw.Write(_payloadSize);
                    bw.Flush();
                    _frameHeader = ms.ToArray();
                }
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override int Read(byte[] buffer, int offset, int count)
            {
                int total = 0;
                if (_prefixPos < _prefix.Length)
                {
                    int n = Math.Min(count, _prefix.Length - _prefixPos);
                    Buffer.BlockCopy(_prefix, _prefixPos, buffer, offset, n);
                    _prefixPos += n;
                    offset += n;
                    count -= n;
                    total += n;
                }
                while (count > 0 && _frameIdx < TotalFrames)
                {
                    if (_framePos < _frameHeader.Length)
                    {
                        int n = Math.Min(count, _frameHeader.Length - _framePos);
                        Buffer.BlockCopy(_frameHeader, _framePos, buffer, offset, n);
                        _framePos += n;
                        offset += n;
                        count -= n;
                        total += n;
                    }
                    else
                    {
                        int payloadRemaining = _frameHeader.Length + _payloadSize - _framePos;
                        if (payloadRemaining > 0)
                        {
                            int n = Math.Min(count, payloadRemaining);
                            Array.Clear(buffer, offset, n);
                            _framePos += n;
                            offset += n;
                            count -= n;
                            total += n;
                        }
                        if (_framePos >= _frameHeader.Length + _payloadSize)
                        {
                            _frameIdx++;
                            _framePos = 0;
                        }
                    }
                }
                return total;
            }
        }

        private sealed class CustomPlacementsHost : IVerseHost<TestBrain>
        {
            private readonly int[] _placements;
            private IReadOnlyList<TestBrain> _brains = Array.Empty<TestBrain>();
            private long _tick;

            public CustomPlacementsHost(VerseConfig config, int[] placements)
            {
                Config = config;
                _placements = placements;
            }

            public VerseConfig Config { get; }
            public bool IsCompleted => _tick >= 2;
            public double SimTime => _tick * Config.FixedDt;
            public long TickCount => _tick;
            public void InitializeForFixture(MatchFixture fixture, IReadOnlyList<TestBrain> sideBrains)
            {
                _brains = sideBrains;
                _tick = 0;
            }
            public void Step(double fixedDt, SlotDecisionMeter? decisionMeter = null)
            {
                _tick++;
                for (int s = 0; s < _brains.Count; s++)
                {
                    int captured = s;
                    if (decisionMeter != null) decisionMeter.Measure(s, () => _brains[captured].Decide(_tick, captured));
                    else _brains[s].Decide(_tick, s);
                }
            }
            public void OnSideForfeited(int sideId) { }
            public IReadOnlyList<int> GetPlacements() => _placements;
            public ulong ComputeStateDigest() => (ulong)_tick;
            public IReadOnlyDictionary<string, double> ReadMetrics(int sideId) => new Dictionary<string, double>();
            public IReadOnlyList<RecordedSideCommand> DrainRecordedCommands() => Array.Empty<RecordedSideCommand>();
            public IReadOnlyList<RecordedSystemEvent> DrainSystemEvents() => Array.Empty<RecordedSystemEvent>();
        }

        private sealed class StallHost : IVerseHost<TestBrain>
        {
            public StallHost(VerseConfig config) => Config = config;
            public VerseConfig Config { get; }
            public bool IsCompleted => false;
            public double SimTime => 0.0;
            public long TickCount => 0L;
            public void InitializeForFixture(MatchFixture fixture, IReadOnlyList<TestBrain> sideBrains) { }
            public void Step(double fixedDt, SlotDecisionMeter? decisionMeter = null) { /* intentionally stalls TickCount */ }
            public void OnSideForfeited(int sideId) { }
            public IReadOnlyList<int> GetPlacements() => new[] { 1, 1 };
            public ulong ComputeStateDigest() => 0UL;
            public IReadOnlyDictionary<string, double> ReadMetrics(int sideId) => new Dictionary<string, double>();
            public IReadOnlyList<RecordedSideCommand> DrainRecordedCommands() => Array.Empty<RecordedSideCommand>();
            public IReadOnlyList<RecordedSystemEvent> DrainSystemEvents() => Array.Empty<RecordedSystemEvent>();
        }

        private sealed class FaultInjectingHost : IVerseHost<TestBrain>, IDisposable
        {
            private readonly VerseConfig _config;
            private MatchFixture _fixture = default!;
            private IReadOnlyList<TestBrain> _brains = Array.Empty<TestBrain>();
            private long _tick;

            public FaultInjectingHost(VerseConfig config) => _config = config;
            public VerseConfig Config => _config;
            public bool IsCompleted => _tick >= 2;
            public double SimTime => _tick * _config.FixedDt;
            public long TickCount => _tick;

            public void InitializeForFixture(MatchFixture fixture, IReadOnlyList<TestBrain> sideBrains)
            {
                if (fixture.ScenarioId == "init_fail") throw new InvalidOperationException("init failed");
                _fixture = fixture;
                _brains = sideBrains;
                _tick = 0;
            }

            public void Step(double fixedDt, SlotDecisionMeter? decisionMeter = null)
            {
                _tick++;
                for (int s = 0; s < _brains.Count; s++)
                {
                    int captured = s;
                    if (decisionMeter != null) decisionMeter.Measure(s, () => _brains[captured].Decide(_tick, captured));
                    else _brains[s].Decide(_tick, s);
                }
            }

            public void OnSideForfeited(int sideId) { }
            public IReadOnlyList<int> GetPlacements()
            {
                if (_fixture.ScenarioId == "place_fail") throw new InvalidOperationException("placements failed");
                return new[] { 1, 2 };
            }
            public ulong ComputeStateDigest() => (ulong)_tick;
            public IReadOnlyDictionary<string, double> ReadMetrics(int sideId) => new Dictionary<string, double>();
            public IReadOnlyList<RecordedSideCommand> DrainRecordedCommands() => Array.Empty<RecordedSideCommand>();
            public IReadOnlyList<RecordedSystemEvent> DrainSystemEvents() => Array.Empty<RecordedSystemEvent>();
            public void Dispose() { }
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
