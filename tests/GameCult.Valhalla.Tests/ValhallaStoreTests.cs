using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using GameCult.Caching;
using GameCult.Valhalla.Caching;
using NUnit.Framework;

namespace GameCult.Valhalla.Tests
{
    [TestFixture]
    public sealed class ValhallaStoreTests
    {
        private string _rootDir = string.Empty;

        [SetUp]
        public void SetUp()
        {
            _rootDir = Path.Combine(Path.GetTempPath(), "valhalla-store-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_rootDir);
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(_rootDir))
            {
                Directory.Delete(_rootDir, recursive: true);
            }
        }

        private static string Sha(string tag) => BotEntryMeta.ComputeBuiltInHash(tag);

        private string NewStoreDir(string name)
        {
            string p = Path.Combine(_rootDir, name);
            Directory.CreateDirectory(p);
            return p;
        }

        private static ValhallaReplayEnvelope CreateSampleReplay(string verseId, string leagueId, int seed)
        {
            var hc = HostDeterminismClass.Parse("net10-win-x64");
            var roster = VerseRosterSpec.Symmetric(2);
            return new ValhallaReplayEnvelope(
                verseId, 1, leagueId, "c1", "k1", Sha("ont"), "scen", seed, "std",
                roster, new[] { "a", "b" }, MatchEndReason.Completed, 1.0, 0.2, 2, 0.1, 0.0,
                CpuBudgetPolicy.Advisory, hc, new[] { Sha("a"), Sha("b") },
                new[] { new ReplayCommandFrame(1, 0, new byte[] { 1, 2 }) },
                new[] { new ReplayDigestFrame(1, 42UL), new ReplayDigestFrame(2, 99UL) },
                Array.Empty<ReplaySystemEvent>(), 99UL);
        }

        private static BenchmarkRunResult CreateSampleRun(
            string verseId,
            string leagueId,
            string runId,
            DateTimeOffset ts,
            bool withReplay)
        {
            var hc = HostDeterminismClass.Parse("net10-win-x64");
            var roster = VerseRosterSpec.Symmetric(2);
            var fixture = new MatchFixture(0, "scen", 7, "std", roster.Sides.ToArray(), new[] { "a", "b" });
            var metricsA = new Dictionary<string, double>(StringComparer.Ordinal) { ["z_metric"] = 2.0, ["a_metric"] = 1.0 };
            var metricsB = new Dictionary<string, double>(StringComparer.Ordinal) { ["a_metric"] = 0.5, ["z_metric"] = 1.5 };
            var roleA = new Dictionary<string, int>(StringComparer.Ordinal) { ["contender"] = 1 };

            var lb = new[]
            {
                new LeaderboardEntry("a", "arch", "strat", SubmissionKind.BuiltIn, Sha("a"), CompetitorStatus.Ok, 1, 1, 0, 0, 0, 0, 2, 0.1, 0.2, 3.0, 1250.0, 26.0, 7.5, roleA, metricsA),
                new LeaderboardEntry("b", "arch", "strat", SubmissionKind.BuiltIn, Sha("b"), CompetitorStatus.Ok, 1, 0, 1, 0, 0, 0, 2, 0.1, 0.2, 1.0, 1150.0, 24.0, 7.5, roleA, metricsB)
            };
            var sideRes = new[]
            {
                new SideMatchResult(0, "contender", 1, "a", 1, false, false, null, 10, 2, 0.2, metricsA),
                new SideMatchResult(1, "contender", 1, "b", 2, false, false, null, 10, 2, 0.2, metricsB)
            };
            ValhallaReplayEnvelope? replay = withReplay ? CreateSampleReplay(verseId, leagueId, 7) : null;
            return new BenchmarkRunResult(
                new BenchmarkRunMetadata(runId, ts, BenchmarkTrack.Eval, verseId, leagueId, 1, "c1", "k1", Sha("ont"), hc, 10.0, CpuBudgetPolicy.ForfeitSide, roster, null, 1, 1, 1),
                lb,
                new[] { new MatchFixtureResult(fixture, MatchEndReason.Completed, 0.2, 2, 99UL, null, sideRes, replay) },
                new Dictionary<string, string>(StringComparer.Ordinal) { ["a"] = Sha("a"), ["b"] = Sha("b") },
                new[] { "warn0" });
        }

        [Test]
        public void KeyEncoding_IsInjectiveAcrossVersesLeaguesAndDelimiters()
        {
            var keys = new HashSet<string>(StringComparer.Ordinal)
            {
                ValhallaKeyEncoding.ChampionKey("v1", "l1", "arch", "strat"),
                ValhallaKeyEncoding.ChampionKey("v1", "l2", "arch", "strat"),
                ValhallaKeyEncoding.ChampionKey("v1:l1", "arch", "strat", "x"),
                ValhallaKeyEncoding.ChampionKey("v1", "l1/arch", "strat", "x"),
                ValhallaKeyEncoding.ChampionKey("v1/l1", "arch:strat", "a", "b"),
                ValhallaKeyEncoding.CandidateKey("v1", "l1", "bot/1:2"),
                ValhallaKeyEncoding.CandidateKey("v1/l1", "bot", "1:2"),
                ValhallaKeyEncoding.HypothesisKey("v1", "l1", "hyp:1"),
                ValhallaKeyEncoding.RunSummaryKey("v1", "l1", "run/1"),
                ValhallaKeyEncoding.RunTelemetryKey("v1", "l1", "run/1"),
                ValhallaKeyEncoding.ReplayKey("v1", "l1", "run/1", 0),
                ValhallaKeyEncoding.SubmissionKey("v1", "l1", "sub/1")
            };
            keys.Should().HaveCount(12);
        }

        [Test]
        public void Store_EnforcesForbiddenMarkers_ReadOnly_CorruptStore_SeedCreateOnly_AndCasGuards()
        {
            // Forbidden directories refused
            foreach (string marker in new[] { "run.cc", "player.cc", "Aetheria.cc" })
            {
                string badDir = NewStoreDir("forbidden-" + marker);
                File.WriteAllBytes(Path.Combine(badDir, marker), new byte[] { 1, 2, 3 });
                Assert.Throws<InvalidOperationException>(() => new CultCacheValhallaStore(badDir));
            }

            // Corrupt store refused
            string corruptDir = NewStoreDir("corrupt");
            File.WriteAllText(Path.Combine(corruptDir, "valhalla.cc"), "not-a-valid-cultcache-manifest");
            Assert.Throws<CultStoreUnreadableException>(() => new CultCacheValhallaStore(corruptDir));

            string dir = NewStoreDir("main");
            var ts = new DateTimeOffset(2026, 12, 23, 4, 0, 0, TimeSpan.Zero);
            var hc = HostDeterminismClass.Parse("net10-win-x64");

            using (var store = new CultCacheValhallaStore(dir, readOnly: false, clock: () => ts))
            {
                var seed = new ChampionSlot("v1", "duelist", "arch", "strat", "seed_bot", hc, 1, "c1", "k1", Sha("ont"), Sha("seed_bot"), ts, "", 0.0, 1200.0, 25.0, 8.0);
                store.SeedChampion(seed).Should().BeTrue();
                store.SeedChampion(seed).Should().BeFalse();

                // RefreshIncumbentRating expectedBotId CAS guard
                store.RefreshIncumbentRating("v1", "duelist", "arch", "strat", "wrong_bot", 1.0, 1210.0, 25.5, 7.5).Should().BeFalse();
                store.RefreshIncumbentRating("v1", "duelist", "arch", "strat", "seed_bot", 2.0, 1230.0, 26.0, 7.0).Should().BeTrue();

                // Re-promoting former champion (seed -> A -> B -> A) without ElementKey collision
                var hyp1 = new HypothesisRecord("h1", "v1", "duelist", ts, "promote A", "sum", "bot_a", "seed_bot", "run-1", true, "ok");
                var champA1 = new ChampionSlot("v1", "duelist", "arch", "strat", "bot_a", hc, 1, "c1", "k1", Sha("ont"), Sha("bot_a"), ts.AddMinutes(1), "run-1", 4.0, 1260.0, 27.0, 6.0);
                store.TryPromoteChampion("v1", "duelist", "arch", "strat", champA1, "seed_bot", hyp1).Should().BeTrue();

                var hyp2 = new HypothesisRecord("h2", "v1", "duelist", ts, "promote B", "sum", "bot_b", "bot_a", "run-2", true, "ok");
                var champB = new ChampionSlot("v1", "duelist", "arch", "strat", "bot_b", hc, 1, "c1", "k1", Sha("ont"), Sha("bot_b"), ts.AddMinutes(2), "run-2", 5.0, 1290.0, 28.0, 5.5);
                store.TryPromoteChampion("v1", "duelist", "arch", "strat", champB, "bot_a", hyp2).Should().BeTrue();

                var hyp3 = new HypothesisRecord("h3", "v1", "duelist", ts, "repromote A", "sum", "bot_a", "bot_b", "run-3", true, "ok");
                var champA2 = new ChampionSlot("v1", "duelist", "arch", "strat", "bot_a", hc, 1, "c1", "k1", Sha("ont"), Sha("bot_a"), ts.AddMinutes(3), "run-3", 6.0, 1320.0, 29.0, 5.0);
                store.TryPromoteChampion("v1", "duelist", "arch", "strat", champA2, "bot_b", hyp3).Should().BeTrue();

                // SaveRun + inline replay + GetRun(includeReplays) + ListRunSummaries
                BenchmarkRunResult run = CreateSampleRun("v1", "duelist", "run-with-replay", ts, withReplay: true);
                store.SaveRun(run);
                store.ListRunSummaries("v1", "duelist").Select(m => m.RunId).Should().Equal("run-with-replay");
                store.GetRun("v1", "duelist", "run-with-replay", includeReplays: false)!.Fixtures[0].Replay.Should().BeNull();
                store.GetRun("v1", "duelist", "run-with-replay", includeReplays: true)!.Fixtures[0].Replay!.FinalDigest.Should().Be(99UL);
                store.ListReplayFixtures("v1", "duelist", "run-with-replay").Should().Equal(0);
            }

            // Re-open ReadOnly & verify full provenance round-trip + ReadOnly mutation refusal
            using (var ro = new CultCacheValhallaStore(dir, readOnly: true))
            {
                LeagueRosterState roster = ro.GetRoster("v1", "duelist");
                roster.Champions.Should().HaveCount(1);
                ChampionSlot active = roster.Champions[0];
                active.BotId.Should().Be("bot_a");
                active.History.Should().HaveCount(3);
                active.History.Select(h => h.Sequence).Should().Equal(1, 2, 3);
                active.History[0].ReplacedUtc.Should().NotBeNull();
                active.History[2].ReplacedUtc.Should().BeNull();

                Assert.Throws<InvalidOperationException>(() => ro.SaveCandidate(
                    new BotCandidateSpec("x", "v1", "duelist", "arch", "strat", SubmissionKind.BuiltIn, Sha("x"), ts)));
                Assert.Throws<InvalidOperationException>(() => ro.SaveReplay("v1", "duelist", "r", 0, CreateSampleReplay("v1", "duelist", 1)));
            }
        }

        [Test]
        public void TwoFreshStores_WithIdenticalPinnedClock_ProduceByteIdenticalMsgpackPages()
        {
            var pinned = new DateTimeOffset(2026, 12, 23, 5, 0, 0, TimeSpan.Zero);
            string d1 = NewStoreDir("det-1");
            string d2 = NewStoreDir("det-2");

            void Populate(string path)
            {
                using var s = new CultCacheValhallaStore(path, readOnly: false, clock: () => pinned);
                string dsl = "rule a:\n  hold()\n";
                s.SaveCandidate(new BotCandidateSpec("c1", "v1", "duelist", "arch", "strat", SubmissionKind.PolicyDsl, BotEntryMeta.ComputePolicyDslHash(dsl), pinned, dsl, "note"));
                s.SaveRun(CreateSampleRun("v1", "duelist", "run-det", pinned, withReplay: true));
            }

            Populate(d1);
            Populate(d2);

            string[] files1 = Directory.GetFiles(Path.Combine(d1, "valhalla.cc.records"), "*.msgpack")
                .Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal).ToArray()!;
            string[] files2 = Directory.GetFiles(Path.Combine(d2, "valhalla.cc.records"), "*.msgpack")
                .Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal).ToArray()!;

            files1.Should().NotBeEmpty();
            files1.Should().Equal(files2);
            for (int i = 0; i < files1.Length; i++)
            {
                byte[] b1 = File.ReadAllBytes(Path.Combine(d1, "valhalla.cc.records", files1[i]));
                byte[] b2 = File.ReadAllBytes(Path.Combine(d2, "valhalla.cc.records", files2[i]));
                b1.Should().Equal(b2, $"file {files1[i]} should be byte-identical");
            }
        }

        [Test]
        public void Concurrent50Trials_AndCrossMethodF1Races_NeverThrowObserveOrCorruptState()
        {
            string dir = NewStoreDir("concurrent");
            var ts = new DateTimeOffset(2026, 12, 23, 6, 0, 0, TimeSpan.Zero);
            var hc = HostDeterminismClass.Parse("net10-win-x64");

            using var store = new CultCacheValhallaStore(dir, readOnly: false, clock: () => ts);
            var seed = new ChampionSlot("v1", "duelist", "arch", "strat", "b0", hc, 1, "c1", "k1", Sha("ont"), Sha("b0"), ts, "", 0.0, 1200.0, 25.0, 8.0);
            store.SeedChampion(seed).Should().BeTrue();
            store.SaveCandidate(new BotCandidateSpec("target_cand", "v1", "duelist", "arch", "strat", SubmissionKind.BuiltIn, Sha("target_cand"), ts));

            // 50-trial concurrent races on SaveCandidate, AppendHypothesis, SaveReplay, TryPromoteChampion + F1 cross-method SaveCandidate+TryPromoteChampion
            Parallel.For(0, 50, i =>
            {
                store.SaveCandidate(new BotCandidateSpec("target_cand", "v1", "duelist", "arch", "strat", SubmissionKind.BuiltIn, Sha("target_cand"), ts.AddSeconds(i), notes: $"v{i}"));
                store.AppendHypothesis(new HypothesisRecord($"hyp-{i}", "v1", "duelist", ts.AddSeconds(i), $"t{i}", "s", "target_cand"));
                store.SaveReplay("v1", "duelist", "shared-run", i, CreateSampleReplay("v1", "duelist", i));

                var nextChamp = new ChampionSlot("v1", "duelist", "arch", "strat", "target_cand", hc, 1, "c1", "k1", Sha("ont"), Sha("target_cand"), ts.AddSeconds(i), $"run-{i}", 5.0, 1300.0, 28.0, 6.0);
                var hyp = new HypothesisRecord($"promo-{i}", "v1", "duelist", ts.AddSeconds(i), "promo", "s", "target_cand", "b0", $"run-{i}", true, "lift");
                store.TryPromoteChampion("v1", "duelist", "arch", "strat", nextChamp, "b0", hyp);
            });

            LeagueRosterState roster = store.GetRoster("v1", "duelist");
            roster.Champions[0].BotId.Should().Be("target_cand");
            roster.Champions[0].History.Should().HaveCount(1);
            roster.Hypotheses.Count(h => h.HypothesisId.StartsWith("promo-", StringComparison.Ordinal)).Should().Be(1);
            store.ListReplayFixtures("v1", "duelist", "shared-run").Should().HaveCount(50);

            // Replay conflict rejects whole SaveRun batch + concurrent SaveReplay + SaveRun (F1)
            store.SaveReplay("v1", "duelist", "conflict-run", 0, CreateSampleReplay("v1", "duelist", 1));
            BenchmarkRunResult conflictRun = CreateSampleRun("v1", "duelist", "conflict-run", ts, withReplay: true);
            Assert.Throws<InvalidOperationException>(() => store.SaveRun(conflictRun));
            store.GetRun("v1", "duelist", "conflict-run").Should().BeNull();

            Parallel.For(0, 20, i =>
            {
                if (i % 2 == 0)
                {
                    store.SaveReplay("v1", "duelist", "cross-run-race", 0, CreateSampleReplay("v1", "duelist", i));
                }
                else
                {
                    try
                    {
                        store.SaveRun(CreateSampleRun("v1", "duelist", "cross-run-race", ts.AddSeconds(i), withReplay: true));
                    }
                    catch (InvalidOperationException)
                    {
                        // Expected when replay or run already landed
                    }
                }
            });
        }
    }
}
