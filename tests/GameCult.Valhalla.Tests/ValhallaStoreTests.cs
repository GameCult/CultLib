using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using GameCult.Caching;
using GameCult.Caching.MessagePack;
using GameCult.Valhalla.Caching;
using MessagePack;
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
            bool withReplay,
            string botA = "a",
            string botB = "b",
            string? ontologyDigest = null,
            BenchmarkTrack track = BenchmarkTrack.Eval,
            SubmissionKind botAKind = SubmissionKind.BuiltIn,
            string? botASha = null,
            HostDeterminismClass? hostClass = null,
            CpuBudgetPolicy cpuPolicy = CpuBudgetPolicy.ForfeitSide,
            double cpuBudgetMs = 10.0)
        {
            HostDeterminismClass hc = hostClass ?? HostDeterminismClass.Parse("net10-win-x64");
            string shaA = botASha ?? Sha(botA);
            string shaB = Sha(botB);
            string ont = ontologyDigest ?? Sha("ont");
            var roster = VerseRosterSpec.Symmetric(2);
            var fixture = new MatchFixture(0, "scen", 7, "std", roster.Sides.ToArray(), new[] { botA, botB });
            var metricsA = new Dictionary<string, double>(StringComparer.Ordinal) { ["z_metric"] = 2.0, ["a_metric"] = 1.0 };
            var metricsB = new Dictionary<string, double>(StringComparer.Ordinal) { ["a_metric"] = 0.5, ["z_metric"] = 1.5 };
            var roleA = new Dictionary<string, int>(StringComparer.Ordinal) { ["contender"] = 1 };

            var lb = new[]
            {
                new LeaderboardEntry(botA, "arch", "strat", botAKind, shaA, CompetitorStatus.Ok, 1, 1, 0, 0, 0, 0, 2, 0.1, 0.2, 3.5, 1250.0, 26.0, 7.5, roleA, metricsA, botAKind == SubmissionKind.PolicyDsl ? ont : null),
                new LeaderboardEntry(botB, "arch", "strat", SubmissionKind.BuiltIn, shaB, CompetitorStatus.Ok, 1, 0, 1, 0, 0, 0, 2, 0.1, 0.2, 1.5, 1150.0, 24.0, 7.5, roleA, metricsB)
            };
            var sideRes = new[]
            {
                new SideMatchResult(0, "contender", 1, botA, 1, false, false, null, 10, 2, 0.2, metricsA),
                new SideMatchResult(1, "contender", 1, botB, 2, false, false, null, 10, 2, 0.2, metricsB)
            };
            ValhallaReplayEnvelope? replay = withReplay ? CreateSampleReplay(verseId, leagueId, 7) : null;
            return new BenchmarkRunResult(
                new BenchmarkRunMetadata(runId, ts, track, verseId, leagueId, 1, "c1", "k1", ont, hc, cpuBudgetMs, cpuPolicy, roster, null, 1, 1, 1),
                lb,
                new[] { new MatchFixtureResult(fixture, MatchEndReason.Completed, 0.2, 2, 99UL, null, sideRes, replay) },
                new Dictionary<string, string>(StringComparer.Ordinal) { [botA] = shaA, [botB] = shaB },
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

                // RefreshIncumbentRating expectedBotId CAS guard & rating consistency validation
                Assert.Throws<ArgumentException>(() =>
                    store.RefreshIncumbentRating("v1", "duelist", "arch", "strat", "seed_bot", 99.0, 1210.0, 25.5, 7.5));
                Assert.Throws<ArgumentOutOfRangeException>(() =>
                    store.RefreshIncumbentRating("v1", "duelist", "arch", "strat", "seed_bot", 25.5, 1210.0, 25.5, 0.0));
                store.RefreshIncumbentRating("v1", "duelist", "arch", "strat", "wrong_bot", 3.0, 1210.0, 25.5, 7.5).Should().BeFalse();
                store.RefreshIncumbentRating("v1", "duelist", "arch", "strat", "seed_bot", 5.0, 1230.0, 26.0, 7.0).Should().BeTrue();

                // Re-promoting former champion (seed -> A -> B -> A) without ElementKey collision
                store.SaveRun(CreateSampleRun("v1", "duelist", "run-1", ts, withReplay: false, botA: "bot_a", botB: "seed_bot"));
                store.SaveRun(CreateSampleRun("v1", "duelist", "run-2", ts, withReplay: false, botA: "bot_b", botB: "bot_a"));
                store.SaveRun(CreateSampleRun("v1", "duelist", "run-3", ts, withReplay: false, botA: "bot_a", botB: "bot_b"));

                var hyp1 = new HypothesisRecord("h1", "v1", "duelist", ts, "promote A", "sum", "bot_a", "seed_bot", "run-1", true, "ok");
                var champA1 = new ChampionSlot("v1", "duelist", "arch", "strat", "bot_a", hc, 1, "c1", "k1", Sha("ont"), Sha("bot_a"), ts.AddMinutes(1), "run-1", 3.5, 1250.0, 26.0, 7.5);
                store.TryPromoteChampion("v1", "duelist", "arch", "strat", champA1, "seed_bot", hyp1).Should().BeTrue();

                var hyp2 = new HypothesisRecord("h2", "v1", "duelist", ts, "promote B", "sum", "bot_b", "bot_a", "run-2", true, "ok");
                var champB = new ChampionSlot("v1", "duelist", "arch", "strat", "bot_b", hc, 1, "c1", "k1", Sha("ont"), Sha("bot_b"), ts.AddMinutes(2), "run-2", 3.5, 1250.0, 26.0, 7.5);
                store.TryPromoteChampion("v1", "duelist", "arch", "strat", champB, "bot_a", hyp2).Should().BeTrue();

                var hyp3 = new HypothesisRecord("h3", "v1", "duelist", ts, "repromote A", "sum", "bot_a", "bot_b", "run-3", true, "ok");
                var champA2 = new ChampionSlot("v1", "duelist", "arch", "strat", "bot_a", hc, 1, "c1", "k1", Sha("ont"), Sha("bot_a"), ts.AddMinutes(3), "run-3", 3.5, 1250.0, 26.0, 7.5);
                store.TryPromoteChampion("v1", "duelist", "arch", "strat", champA2, "bot_b", hyp3).Should().BeTrue();

                // SaveRun + inline replay + GetRun(includeReplays) + ListRunSummaries
                BenchmarkRunResult run = CreateSampleRun("v1", "duelist", "run-with-replay", ts, withReplay: true);
                store.SaveRun(run);
                store.ListRunSummaries("v1", "duelist").Select(m => m.RunId).Should().Equal("run-1", "run-2", "run-3", "run-with-replay");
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
                var hc = HostDeterminismClass.Parse("net10-win-x64");
                string dsl = "rule a:\n  hold()\n";
                string dslSha = BotEntryMeta.ComputePolicyDslHash(dsl);
                s.SeedChampion(new ChampionSlot("v1", "duelist", "arch", "strat", "b0", hc, 1, "c1", "k1", Sha("ont"), Sha("b0"), pinned, "", 0.0, 1200.0, 25.0, 8.0));
                s.SaveCandidate(new BotCandidateSpec("c1", "v1", "duelist", "arch", "strat", SubmissionKind.PolicyDsl, dslSha, pinned, dsl, "note", ontologyDigest: Sha("ont")));
                s.AppendHypothesis(new HypothesisRecord("h0", "v1", "duelist", pinned, "init", "sum", "c1"));
                BenchmarkRunResult run = CreateSampleRun("v1", "duelist", "run-det", pinned, withReplay: true, botA: "c1", botB: "b0", botAKind: SubmissionKind.PolicyDsl, botASha: dslSha);
                s.SaveRun(run);
                var promoChamp = new ChampionSlot("v1", "duelist", "arch", "strat", "c1", hc, 1, "c1", "k1", Sha("ont"), dslSha, pinned, "run-det", 3.5, 1250.0, 26.0, 7.5);
                s.TryPromoteChampion("v1", "duelist", "arch", "strat", promoChamp, "b0",
                    new HypothesisRecord("h-promo", "v1", "duelist", pinned, "promo", "sum", "c1", "b0", "run-det", true, "lift"));
                s.SaveSubmission(new BenchmarkSubmissionReport("sub-det", "run-det", pinned, BenchmarkTrack.Eval, "v1", "duelist", hc,
                    "c1", "b0", dslSha, Sha("b0"), new PromotionVerdict(true, Array.Empty<string>(), 2.0, run.Leaderboard[0], run.Leaderboard[1], "c1", "b0"), "# ok"));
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
            store.SaveRun(CreateSampleRun("v1", "duelist", "eval-shared", ts, withReplay: false, botA: "target_cand", botB: "b0"));

            // 50-trial concurrent races on SaveCandidate, AppendHypothesis, SaveReplay, TryPromoteChampion + F1 cross-method SaveCandidate+TryPromoteChampion
            Parallel.For(0, 50, i =>
            {
                store.SaveCandidate(new BotCandidateSpec("target_cand", "v1", "duelist", "arch", "strat", SubmissionKind.BuiltIn, Sha("target_cand"), ts));
                store.SaveCandidate(new BotCandidateSpec($"cand-{i}", "v1", "duelist", "arch", "strat", SubmissionKind.BuiltIn, Sha($"cand-{i}"), ts.AddSeconds(i), notes: $"v{i}"));
                store.AppendHypothesis(new HypothesisRecord($"hyp-{i}", "v1", "duelist", ts.AddSeconds(i), $"t{i}", "s", "target_cand"));
                store.SaveReplay("v1", "duelist", "shared-run", i, CreateSampleReplay("v1", "duelist", i));

                var nextChamp = new ChampionSlot("v1", "duelist", "arch", "strat", "target_cand", hc, 1, "c1", "k1", Sha("ont"), Sha("target_cand"), ts.AddSeconds(i), "eval-shared", 3.5, 1250.0, 26.0, 7.5);
                var hyp = new HypothesisRecord($"promo-{i}", "v1", "duelist", ts.AddSeconds(i), "promo", "s", "target_cand", "b0", "eval-shared", true, "lift");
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
                    try
                    {
                        store.SaveReplay("v1", "duelist", "cross-run-race", 0, CreateSampleReplay("v1", "duelist", i));
                    }
                    catch (InvalidOperationException)
                    {
                        // Expected when a conflicting replay or run already landed
                    }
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

        [Test]
        public void Regression_SaveRunScopeMismatch_PromoteHypOverwriteAndHistory_AndGetRunSideOrder()
        {
            string dir = NewStoreDir("regressions");
            var ts = new DateTimeOffset(2026, 12, 23, 7, 0, 0, TimeSpan.Zero);
            var hc = HostDeterminismClass.Parse("net10-win-x64");

            using var store = new CultCacheValhallaStore(dir, readOnly: false, clock: () => ts);

            // 1. SaveRun rejects inline replay whose VerseId or LeagueId does not match Metadata
            var roster = VerseRosterSpec.Symmetric(2);
            var fx = new MatchFixture(0, "scen", 7, "std", roster.Sides.ToArray(), new[] { "a", "b" });
            var metrics = new Dictionary<string, double>(StringComparer.Ordinal);
            var roleA = new Dictionary<string, int>(StringComparer.Ordinal) { ["contender"] = 1 };
            var lb = new[]
            {
                new LeaderboardEntry("a", "arch", "strat", SubmissionKind.BuiltIn, Sha("a"), CompetitorStatus.Ok, 1, 1, 0, 0, 0, 0, 2, 0.1, 0.2, 3.0, 1250.0, 26.0, 7.5, roleA, metrics),
                new LeaderboardEntry("b", "arch", "strat", SubmissionKind.BuiltIn, Sha("b"), CompetitorStatus.Ok, 1, 0, 1, 0, 0, 0, 2, 0.1, 0.2, 1.0, 1150.0, 24.0, 7.5, roleA, metrics)
            };
            var sideRes = new[]
            {
                new SideMatchResult(0, "contender", 1, "a", 1, false, false, null, 10, 2, 0.2, metrics),
                new SideMatchResult(1, "contender", 1, "b", 2, false, false, null, 10, 2, 0.2, metrics)
            };
            var badScopeRun = new BenchmarkRunResult(
                new BenchmarkRunMetadata("bad-scope-run", ts, BenchmarkTrack.Eval, "v1", "l1", 1, "c1", "k1", Sha("ont"), hc, 10.0, CpuBudgetPolicy.ForfeitSide, roster, null, 1, 1, 1),
                lb,
                new[] { new MatchFixtureResult(fx, MatchEndReason.Completed, 0.2, 2, 99UL, null, sideRes, CreateSampleReplay("v2", "l2", 7)) },
                new Dictionary<string, string>(StringComparer.Ordinal) { ["a"] = Sha("a"), ["b"] = Sha("b") },
                Array.Empty<string>());
            Assert.Throws<ArgumentException>(() => store.SaveRun(badScopeRun));
            store.GetRun("v1", "l1", "bad-scope-run").Should().BeNull();

            // 2. TryPromoteChampion refuses to overwrite existing HypothesisRecord & never lets caller replace stored History
            store.SaveRun(CreateSampleRun("v1", "l1", "r1", ts, withReplay: false, botA: "b1", botB: "b0"));
            store.SaveRun(CreateSampleRun("v1", "l1", "r2", ts, withReplay: false, botA: "b2", botB: "b1"));
            store.SaveRun(CreateSampleRun("v1", "l1", "r3", ts, withReplay: false, botA: "b2", botB: "b1"));

            var seed = new ChampionSlot("v1", "l1", "arch", "strat", "b0", hc, 1, "c1", "k1", Sha("ont"), Sha("b0"), ts, "", 0.0, 1200.0, 25.0, 8.0);
            store.SeedChampion(seed).Should().BeTrue();
            var h1 = new HypothesisRecord("hyp-dup", "v1", "l1", ts, "first", "orig", "b1", "b0", "r1", true, "ok");
            var c1 = new ChampionSlot("v1", "l1", "arch", "strat", "b1", hc, 1, "c1", "k1", Sha("ont"), Sha("b1"), ts.AddMinutes(1), "r1", 3.5, 1250.0, 26.0, 7.5);
            store.TryPromoteChampion("v1", "l1", "arch", "strat", c1, "b0", h1).Should().BeTrue();

            var hOverwrite = new HypothesisRecord("hyp-dup", "v1", "l1", ts.AddMinutes(2), "tampered", "tampered", "b2", "b1", "r2", false, "tampered");
            var c2 = new ChampionSlot("v1", "l1", "arch", "strat", "b2", hc, 1, "c1", "k1", Sha("ont"), Sha("b2"), ts.AddMinutes(2), "r2", 3.5, 1250.0, 26.0, 7.5);
            Assert.Throws<InvalidOperationException>(() => store.TryPromoteChampion("v1", "l1", "arch", "strat", c2, "b1", hOverwrite));
            LeagueRosterState afterRefused = store.GetRoster("v1", "l1");
            afterRefused.Champions[0].BotId.Should().Be("b1");
            afterRefused.Hypotheses.Single(h => h.HypothesisId == "hyp-dup").Title.Should().Be("first");

            // Longer fabricated history in nextChampion must be ignored; strictly append 1 entry onto currentChamp.History
            var fabricatedHistory = new[]
            {
                new ChampionHistoryEntry(1, ts, ts.AddSeconds(1), "fake1", "r0", Sha("f1"), 0.0, 1200.0, 25.0, 8.0),
                new ChampionHistoryEntry(2, ts, ts.AddSeconds(2), "fake2", "r0", Sha("f2"), 0.0, 1200.0, 25.0, 8.0),
                new ChampionHistoryEntry(3, ts, ts.AddSeconds(3), "fake3", "r0", Sha("f3"), 0.0, 1200.0, 25.0, 8.0),
                new ChampionHistoryEntry(4, ts, null, "fake4", "r0", Sha("f4"), 0.0, 1200.0, 25.0, 8.0)
            };
            var c2Fabricated = new ChampionSlot("v1", "l1", "arch", "strat", "b2", hc, 1, "c1", "k1", Sha("ont"), Sha("b2"), ts.AddMinutes(3), "r3", 3.5, 1250.0, 26.0, 7.5, fabricatedHistory);
            var h3 = new HypothesisRecord("hyp-3", "v1", "l1", ts.AddMinutes(3), "promote b2", "sum", "b2", "b1", "r3", true, "ok");
            store.TryPromoteChampion("v1", "l1", "arch", "strat", c2Fabricated, "b1", h3).Should().BeTrue();
            ChampionSlot promoted = store.GetRoster("v1", "l1").Champions[0];
            promoted.History.Select(e => e.BotId).Should().Equal("b1", "b2");
            promoted.History.Select(e => e.Sequence).Should().Equal(1, 2);

            // 3. SaveRun with out-of-order SideResults [side1, side0] rehydrates sorted by SideId [0, 1]
            var reversedSideRes = new[] { sideRes[1], sideRes[0] };
            var reversedRun = new BenchmarkRunResult(
                new BenchmarkRunMetadata("reversed-run", ts, BenchmarkTrack.Eval, "v1", "l1", 1, "c1", "k1", Sha("ont"), hc, 10.0, CpuBudgetPolicy.ForfeitSide, roster, null, 1, 1, 1),
                lb,
                new[] { new MatchFixtureResult(fx, MatchEndReason.Completed, 0.2, 2, 99UL, null, reversedSideRes, null) },
                new Dictionary<string, string>(StringComparer.Ordinal) { ["a"] = Sha("a"), ["b"] = Sha("b") },
                Array.Empty<string>());
            store.SaveRun(reversedRun);
            BenchmarkRunResult loaded = store.GetRun("v1", "l1", "reversed-run")!;
            loaded.Fixtures[0].Fixture.SideBotIds.Should().Equal("a", "b");
            loaded.Fixtures[0].SideResults.Select(s => s.SideId).Should().Equal(0, 1);
            loaded.Fixtures[0].SideResults.Select(s => s.BotId).Should().Equal("a", "b");
        }

        [Test]
        public void Refresh_SeesCrossInstanceWrites_OverwriteRefusedOnHypAndReplay_AndGenericMarkersWork()
        {
            var ts = new DateTimeOffset(2026, 12, 23, 8, 0, 0, TimeSpan.Zero);
            var hc = HostDeterminismClass.Parse("net10-win-x64");

            // Generic *.cc marker & caller-configured marker refused
            string foreignCcDir = NewStoreDir("foreign-cc");
            File.WriteAllBytes(Path.Combine(foreignCcDir, "custom_game.cc"), new byte[] { 1, 2, 3 });
            Assert.Throws<InvalidOperationException>(() => new CultCacheValhallaStore(foreignCcDir));

            string customMarkerDir = NewStoreDir("custom-marker");
            File.WriteAllText(Path.Combine(customMarkerDir, "lock.sentinel"), "x");
            Assert.Throws<InvalidOperationException>(() =>
                new CultCacheValhallaStore(customMarkerDir, forbiddenStoreMarkers: new[] { "lock.sentinel" }));

            string dir = NewStoreDir("refresh-and-overwrite");
            using var writer = new CultCacheValhallaStore(dir, readOnly: false, clock: () => ts);
            using var reader = new CultCacheValhallaStore(dir, readOnly: true);

            reader.GetRoster("v1", "l1").Candidates.Should().BeEmpty();

            string ontDigest = Sha("ont-dsl");
            string dsl = "rule go:\n  hold()\n";
            var cand = new BotCandidateSpec(
                "cand_dsl", "v1", "l1", "dsl", "strat",
                SubmissionKind.PolicyDsl, BotEntryMeta.ComputePolicyDslHash(dsl), ts, dsl, "notes", ontDigest);
            writer.SaveCandidate(cand);
            writer.AppendHypothesis(new HypothesisRecord("hyp-1", "v1", "l1", ts, "title1", "sum1", "cand_dsl"));
            writer.SaveReplay("v1", "l1", "run-1", 0, CreateSampleReplay("v1", "l1", 10));

            // Before Refresh, long-lived reader still holds open-time snapshot
            reader.GetCandidate("v1", "l1", "cand_dsl").Should().BeNull();

            reader.Refresh();
            BotCandidateSpec? loadedCand = reader.GetCandidate("v1", "l1", "cand_dsl");
            loadedCand.Should().NotBeNull();
            loadedCand!.OntologyDigest.Should().Be(ontDigest);
            reader.ListHypotheses("v1", "l1").Should().HaveCount(1);
            reader.GetReplay("v1", "l1", "run-1", 0)!.Seed.Should().Be(10);

            // Idempotent same-content AppendHypothesis & SaveReplay succeed; different content throws
            writer.AppendHypothesis(new HypothesisRecord("hyp-1", "v1", "l1", ts, "title1", "sum1", "cand_dsl"));
            Assert.Throws<InvalidOperationException>(() =>
                writer.AppendHypothesis(new HypothesisRecord("hyp-1", "v1", "l1", ts, "tampered", "sum1", "cand_dsl")));
            writer.ListHypotheses("v1", "l1").Single().Title.Should().Be("title1");

            writer.SaveReplay("v1", "l1", "run-1", 0, CreateSampleReplay("v1", "l1", 10));
            Assert.Throws<InvalidOperationException>(() =>
                writer.SaveReplay("v1", "l1", "run-1", 0, CreateSampleReplay("v1", "l1", 99)));
            writer.GetReplay("v1", "l1", "run-1", 0)!.Seed.Should().Be(10);
        }

        [Test]
        public void SoulW1C_TryPromoteChampionOntologyGuards_AndRunMetadataRoundTrip()
        {
            string dir = NewStoreDir("soul-w1c");
            var ts = new DateTimeOffset(2026, 12, 23, 5, 0, 0, TimeSpan.Zero);
            var hc = HostDeterminismClass.Current();
            using var store = new CultCacheValhallaStore(dir, readOnly: false, clock: () => ts);

            store.SeedChampion(new ChampionSlot("v1", "duelist", "arch", "strat", "b0", hc, 1, "c1", "k1", Sha("ont"), Sha("b0"), ts, "", 0.0, 1200.0, 25.0, 8.0));
            string dsl = "rule a:\n  hold()\n";
            string dslHash = BotEntryMeta.ComputePolicyDslHash(dsl);

            // Empty PolicyDsl BotCandidateSpec.OntologyDigest rejected by TryPromoteChampion
            store.SaveCandidate(new BotCandidateSpec("c_empty", "v1", "duelist", "arch", "strat", SubmissionKind.PolicyDsl, dslHash, ts, dsl, "empty-ont"));
            store.SaveCandidate(new BotCandidateSpec("c_mismatch", "v1", "duelist", "arch", "strat", SubmissionKind.PolicyDsl, dslHash, ts, dsl, "mismatch-ont", ontologyDigest: Sha("wrong-ont")));
            BenchmarkRunResult evalRun = CreateSampleRun("v1", "duelist", "run-ont-check", ts, withReplay: false);
            store.SaveRun(evalRun);

            var champEmpty = new ChampionSlot("v1", "duelist", "arch", "strat", "c_empty", hc, 1, "c1", "k1", evalRun.Metadata.OntologyDigest, dslHash, ts, "run-ont-check", 3.5, 1250.0, 26.0, 7.5);
            Assert.Throws<InvalidOperationException>(() =>
                store.TryPromoteChampion("v1", "duelist", "arch", "strat", champEmpty, "b0",
                    new HypothesisRecord("h-empty", "v1", "duelist", ts, "t", "s", "c_empty", "b0", "run-ont-check", true, "ok")));

            // Mismatched PolicyDsl BotCandidateSpec.OntologyDigest vs ChampionSlot/evalRun rejected
            var champMismatch = new ChampionSlot("v1", "duelist", "arch", "strat", "c_mismatch", hc, 1, "c1", "k1", evalRun.Metadata.OntologyDigest, dslHash, ts, "run-ont-check", 3.5, 1250.0, 26.0, 7.5);
            Assert.Throws<InvalidOperationException>(() =>
                store.TryPromoteChampion("v1", "duelist", "arch", "strat", champMismatch, "b0",
                    new HypothesisRecord("h-mis", "v1", "duelist", ts, "t", "s", "c_mismatch", "b0", "run-ont-check", true, "ok")));

            // Run metadata & leaderboard round-trip check
            BenchmarkRunResult? loaded = store.GetRun("v1", "duelist", "run-ont-check");
            loaded.Should().NotBeNull();
            loaded!.Metadata.CpuWarmupCalls.Should().Be(evalRun.Metadata.CpuWarmupCalls);
            loaded.Metadata.CpuConsecutiveViolationsToForfeit.Should().Be(evalRun.Metadata.CpuConsecutiveViolationsToForfeit);
            loaded.Leaderboard.Select(e => e.OntologyDigest).Should().Equal(evalRun.Leaderboard.Select(e => e.OntologyDigest));
            for (int i = 0; i < loaded.Fixtures.Count; i++)
            {
                for (int s = 0; s < loaded.Fixtures[i].SideResults.Count; s++)
                {
                    loaded.Fixtures[i].SideResults[s].PostWarmupDecisionCalls.Should().Be(evalRun.Fixtures[i].SideResults[s].PostWarmupDecisionCalls);
                    loaded.Fixtures[i].SideResults[s].PostWarmupDecisionStopwatchTicks.Should().Be(evalRun.Fixtures[i].SideResults[s].PostWarmupDecisionStopwatchTicks);
                }
            }
        }

        [Test]
        public void Round2_TryPromoteChampion_MultiInstanceStaleCache_PullsEvalRunAndIncumbent()
        {
            string dir = NewStoreDir("r2-stale-promote");
            var ts = new DateTimeOffset(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);
            var hc = HostDeterminismClass.Current();
            string ontX = Sha("ont-X");
            string ontY = Sha("ont-Y");

            using var storeA = new CultCacheValhallaStore(dir, readOnly: false, clock: () => ts);
            storeA.SeedChampion(new ChampionSlot("v1", "duelist", "arch", "strat", "b0", hc, 1, "c1", "k1", ontX, Sha("b0"), ts, "", 0.0, 1200.0, 25.0, 8.0))
                .Should().BeTrue();

            // Open stale stores B and C BEFORE storeA saves eval-1 and promotes bot_v1; neither calls Refresh().
            using var storeB = new CultCacheValhallaStore(dir, readOnly: false, clock: () => ts);
            using var storeC = new CultCacheValhallaStore(dir, readOnly: false, clock: () => ts);

            // Process A saves eval-1 with OntologyDigest = X
            var roster = VerseRosterSpec.Symmetric(2);
            var fx = new MatchFixture(0, "scen", 7, "std", roster.Sides.ToArray(), new[] { "bot_v1", "b0" });
            var emptyM = new Dictionary<string, double>(StringComparer.Ordinal);
            var roleA = new Dictionary<string, int>(StringComparer.Ordinal) { ["contender"] = 1 };
            var evalRun = new BenchmarkRunResult(
                new BenchmarkRunMetadata("eval-1", ts, BenchmarkTrack.Eval, "v1", "duelist", 1, "c1", "k1", ontX, hc, 10.0, CpuBudgetPolicy.ForfeitSide, roster, null, 1, 1, 1),
                new[]
                {
                    new LeaderboardEntry("bot_v1", "arch", "strat", SubmissionKind.BuiltIn, Sha("bot_v1"), CompetitorStatus.Ok, 1, 1, 0, 0, 0, 0, 2, 0.1, 0.2, 3.5, 1250.0, 26.0, 7.5, roleA, emptyM),
                    new LeaderboardEntry("b0", "arch", "strat", SubmissionKind.BuiltIn, Sha("b0"), CompetitorStatus.Ok, 1, 0, 1, 0, 0, 0, 2, 0.1, 0.2, 1.5, 1150.0, 24.0, 7.5, roleA, emptyM)
                },
                new[]
                {
                    new MatchFixtureResult(fx, MatchEndReason.Completed, 0.2, 2, 99UL, null, new[]
                    {
                        new SideMatchResult(0, "contender", 1, "bot_v1", 1, false, false, null, 10, 2, 0.2, emptyM),
                        new SideMatchResult(1, "contender", 1, "b0", 2, false, false, null, 10, 2, 0.2, emptyM)
                    }, null)
                },
                new Dictionary<string, string>(StringComparer.Ordinal) { ["bot_v1"] = Sha("bot_v1"), ["b0"] = Sha("b0") },
                Array.Empty<string>());
            storeA.SaveRun(evalRun);

            // Process B (stale cache, never called Refresh()) attempts TryPromoteChampion with EvalRunId = "eval-1" and OntologyDigest = Y -> MUST reject!
            var badOntChamp = new ChampionSlot("v1", "duelist", "arch", "strat", "bot_v1", hc, 1, "c1", "k1", ontY, Sha("bot_v1"), ts.AddMinutes(1), "eval-1", 3.5, 1250.0, 26.0, 7.5);
            var badOntEx = Assert.Throws<InvalidOperationException>(() =>
                storeB.TryPromoteChampion(
                    "v1",
                    "duelist",
                    "arch",
                    "strat",
                    badOntChamp,
                    expectedIncumbentBotId: "b0",
                    new HypothesisRecord("hyp-bad-ont", "v1", "duelist", ts.AddMinutes(1), "t", "s", "bot_v1", "b0", "eval-1", true, "ok")));
            badOntEx!.Message.Should().Contain("eval-1").And.Contain("OntologyDigest");

            // Process A saves eval-2 (for bot_v2) and promotes bot_v1 (EvalRunId = "eval-1", OntologyDigest = X)
            storeA.SaveRun(CreateSampleRun("v1", "duelist", "eval-2", ts, withReplay: false, botA: "bot_v2", botB: "bot_v1", ontologyDigest: ontX, hostClass: hc));
            var champV1 = new ChampionSlot("v1", "duelist", "arch", "strat", "bot_v1", hc, 1, "c1", "k1", ontX, Sha("bot_v1"), ts.AddMinutes(1), "eval-1", 3.5, 1250.0, 26.0, 7.5);
            storeA.TryPromoteChampion(
                    "v1",
                    "duelist",
                    "arch",
                    "strat",
                    champV1,
                    expectedIncumbentBotId: "b0",
                    new HypothesisRecord("hyp-v1", "v1", "duelist", ts.AddMinutes(1), "v1", "s", "bot_v1", "b0", "eval-1", true, "ok"))
                .Should().BeTrue();

            // Process C (stale cache, never called Refresh()) promotes bot_v2 expecting incumbent "bot_v1" and eval-2 -> MUST succeed cleanly!
            var champV2 = new ChampionSlot("v1", "duelist", "arch", "strat", "bot_v2", hc, 1, "c1", "k1", ontX, Sha("bot_v2"), ts.AddMinutes(2), "eval-2", 3.5, 1250.0, 26.0, 7.5);
            storeC.TryPromoteChampion(
                    "v1",
                    "duelist",
                    "arch",
                    "strat",
                    champV2,
                    expectedIncumbentBotId: "bot_v1",
                    new HypothesisRecord("hyp-v2", "v1", "duelist", ts.AddMinutes(2), "v2", "s", "bot_v2", "bot_v1", "eval-2", true, "ok"))
                .Should().BeTrue();

            storeA.Refresh();
            ChampionSlot active = storeA.GetRoster("v1", "duelist").Champions.Single();
            active.BotId.Should().Be("bot_v2");
            active.History.Select(h => h.BotId).Should().Equal("bot_v1", "bot_v2");
        }

        [Test]
        public void Round3_ReadOnlyMissingDir_SaveOverwriteGuards_TryPromoteEvalGuards_AndRetiredSourceKind()
        {
            var ts = new DateTimeOffset(2027, 1, 1, 15, 0, 0, TimeSpan.Zero);
            var hc = HostDeterminismClass.Current();

            // 1. readOnly: true on missing directory throws DirectoryNotFoundException and does NOT create directory
            string missingDir = Path.Combine(_rootDir, "does-not-exist");
            Assert.Throws<DirectoryNotFoundException>(() => new CultCacheValhallaStore(missingDir, readOnly: true));
            Directory.Exists(missingDir).Should().BeFalse();

            string dir = NewStoreDir("r3-guards");
            using var store = new CultCacheValhallaStore(dir, readOnly: false, clock: () => ts);
            store.SeedChampion(new ChampionSlot("v1", "duelist", "arch", "strat", "b0", hc, 1, "c1", "k1", Sha("ont"), Sha("b0"), ts, "", 0.0, 1200.0, 25.0, 8.0))
                .Should().BeTrue();

            // 2. SaveCandidate: identical re-save succeeds, conflicting overwrite throws InvalidOperationException
            var cand1 = new BotCandidateSpec("c1", "v1", "duelist", "arch", "strat", SubmissionKind.BuiltIn, Sha("c1"), ts, notes: "first");
            store.SaveCandidate(cand1);
            store.SaveCandidate(new BotCandidateSpec("c1", "v1", "duelist", "arch", "strat", SubmissionKind.BuiltIn, Sha("c1"), ts, notes: "first"));
            Assert.Throws<InvalidOperationException>(() =>
                store.SaveCandidate(new BotCandidateSpec("c1", "v1", "duelist", "arch", "strat", SubmissionKind.BuiltIn, Sha("c1"), ts, notes: "tampered")));
            store.GetCandidate("v1", "duelist", "c1")!.Notes.Should().Be("first");

            // 3. SaveSubmission: identical re-save (even with NaN ConservativeLift) succeeds, conflicting overwrite throws InvalidOperationException
            var sub1 = new BenchmarkSubmissionReport(
                "sub-1", "run-1", ts, BenchmarkTrack.Eval, "v1", "duelist", hc,
                "c1", "b0", Sha("c1"), Sha("b0"),
                new PromotionVerdict(false, new[] { "reason1" }, double.NaN, null, null, "c1", "b0"),
                "# card");
            store.SaveSubmission(sub1);
            store.SaveSubmission(new BenchmarkSubmissionReport(
                "sub-1", "run-1", ts, BenchmarkTrack.Eval, "v1", "duelist", hc,
                "c1", "b0", Sha("c1"), Sha("b0"),
                new PromotionVerdict(false, new[] { "reason1" }, double.NaN, null, null, "c1", "b0"),
                "# card"));
            Assert.Throws<InvalidOperationException>(() =>
                store.SaveSubmission(new BenchmarkSubmissionReport(
                    "sub-1", "run-1", ts, BenchmarkTrack.Eval, "v1", "duelist", hc,
                    "c1", "b0", Sha("c1"), Sha("b0"),
                    new PromotionVerdict(true, Array.Empty<string>(), 1.0, null, null, "c1", "b0"),
                    "# tampered")));
            store.GetSubmission("v1", "duelist", "sub-1")!.Verdict.Accepted.Should().BeFalse();

            // 4. TryPromoteChampion enforces referenced EvalRun existence, Track == Eval, BotId membership, and OntologyDigest
            var candChamp = new ChampionSlot("v1", "duelist", "arch", "strat", "c1", hc, 1, "c1", "k1", Sha("ont"), Sha("c1"), ts.AddMinutes(1), "missing-run", 3.5, 1250.0, 26.0, 7.5);
            Assert.Throws<InvalidOperationException>(() =>
                store.TryPromoteChampion("v1", "duelist", "arch", "strat", candChamp, "b0",
                    new HypothesisRecord("h-missing-run", "v1", "duelist", ts, "t", "s", "c1", "b0", "missing-run", true, "ok")));

            store.SaveRun(CreateSampleRun("v1", "duelist", "dev-run", ts, withReplay: false, botA: "c1", botB: "b0", track: BenchmarkTrack.Dev));
            var devChamp = new ChampionSlot("v1", "duelist", "arch", "strat", "c1", hc, 1, "c1", "k1", Sha("ont"), Sha("c1"), ts.AddMinutes(1), "dev-run", 3.5, 1250.0, 26.0, 7.5);
            Assert.Throws<InvalidOperationException>(() =>
                store.TryPromoteChampion("v1", "duelist", "arch", "strat", devChamp, "b0",
                    new HypothesisRecord("h-dev-run", "v1", "duelist", ts, "t", "s", "c1", "b0", "dev-run", true, "ok")));

            store.SaveRun(CreateSampleRun("v1", "duelist", "eval-other-bots", ts, withReplay: false, botA: "other1", botB: "other2", track: BenchmarkTrack.Eval));
            var absentBotChamp = new ChampionSlot("v1", "duelist", "arch", "strat", "c1", hc, 1, "c1", "k1", Sha("ont"), Sha("c1"), ts.AddMinutes(1), "eval-other-bots", 3.5, 1250.0, 26.0, 7.5);
            Assert.Throws<InvalidOperationException>(() =>
                store.TryPromoteChampion("v1", "duelist", "arch", "strat", absentBotChamp, "b0",
                    new HypothesisRecord("h-absent-bot", "v1", "duelist", ts, "t", "s", "c1", "b0", "eval-other-bots", true, "ok")));

            // Empty/whitespace EvalRunId rejected immediately (even on unseeded lineage) and never bricks GetRoster
            foreach (string badEvalRunId in new[] { "", "   " })
            {
                var emptyRunChamp = new ChampionSlot("v1", "duelist", "arch2", "strat2", "c1", hc, 1, "c1", "k1", Sha("ont"), Sha("c1"), ts.AddMinutes(1), badEvalRunId, 3.5, 1250.0, 26.0, 7.5);
                Assert.Throws<ArgumentException>(() =>
                    store.TryPromoteChampion("v1", "duelist", "arch2", "strat2", emptyRunChamp, expectedIncumbentBotId: null,
                        new HypothesisRecord("h-empty-eval-id", "v1", "duelist", ts, "t", "s", "c1", null, null, true, "ok")));
            }
            store.GetRoster("v1", "duelist").Champions.Should().NotContain(c => c.ArchitectureId == "arch2");

            // SourceSha256 mismatch, non-Ok Status, and duplicate Leaderboard BotId in EvalRun rejected
            var roster = VerseRosterSpec.Symmetric(2);
            var fx = new MatchFixture(0, "scen", 7, "std", roster.Sides.ToArray(), new[] { "c1", "b0" });
            var roleA = new Dictionary<string, int>(StringComparer.Ordinal) { ["contender"] = 1 };
            var emptyM = new Dictionary<string, double>(StringComparer.Ordinal);
            var sideRes = new[]
            {
                new SideMatchResult(0, "contender", 1, "c1", 1, false, false, null, 10, 2, 0.2, emptyM),
                new SideMatchResult(1, "contender", 1, "b0", 2, false, false, null, 10, 2, 0.2, emptyM)
            };
            store.SaveRun(new BenchmarkRunResult(
                new BenchmarkRunMetadata("eval-faulted-cand", ts, BenchmarkTrack.Eval, "v1", "duelist", 1, "c1", "k1", Sha("ont"), hc, 10.0, CpuBudgetPolicy.ForfeitSide, roster, null, 1, 1, 1),
                new[]
                {
                    new LeaderboardEntry("c1", "arch", "strat", SubmissionKind.BuiltIn, Sha("c1"), CompetitorStatus.Faulted, 1, 1, 0, 0, 0, 1, 2, 0.1, 0.2, 3.5, 1250.0, 26.0, 7.5, roleA, emptyM),
                    new LeaderboardEntry("b0", "arch", "strat", SubmissionKind.BuiltIn, Sha("b0"), CompetitorStatus.Ok, 1, 0, 1, 0, 0, 0, 2, 0.1, 0.2, 1.5, 1150.0, 24.0, 7.5, roleA, emptyM)
                },
                new[] { new MatchFixtureResult(fx, MatchEndReason.Faulted, 0.2, 2, 99UL, "boom", sideRes, null) },
                new Dictionary<string, string>(StringComparer.Ordinal) { ["c1"] = Sha("c1"), ["b0"] = Sha("b0") },
                Array.Empty<string>()));
            var faultedCandChamp = new ChampionSlot("v1", "duelist", "arch", "strat", "c1", hc, 1, "c1", "k1", Sha("ont"), Sha("c1"), ts.AddMinutes(1), "eval-faulted-cand", 3.5, 1250.0, 26.0, 7.5);
            Assert.Throws<InvalidOperationException>(() =>
                store.TryPromoteChampion("v1", "duelist", "arch", "strat", faultedCandChamp, "b0",
                    new HypothesisRecord("h-faulted-cand", "v1", "duelist", ts, "t", "s", "c1", "b0", "eval-faulted-cand", true, "ok")));

            store.SaveRun(CreateSampleRun("v1", "duelist", "eval-ok-c1", ts, withReplay: false, botA: "c1", botB: "b0", track: BenchmarkTrack.Eval));
            var wrongShaChamp = new ChampionSlot("v1", "duelist", "arch", "strat", "c1", hc, 1, "c1", "k1", Sha("ont"), Sha("other-sha"), ts.AddMinutes(1), "eval-ok-c1", 3.5, 1250.0, 26.0, 7.5);
            Assert.Throws<InvalidOperationException>(() =>
                store.TryPromoteChampion("v1", "duelist", "arch", "strat", wrongShaChamp, "b0",
                    new HypothesisRecord("h-wrong-sha", "v1", "duelist", ts, "t", "s", "c1", "b0", "eval-ok-c1", true, "ok")));

            // Duplicate BotId entries in EvalRun.Leaderboard (with distinct ElementKeys) rejected by TryPromoteChampion
            string dupDir = NewStoreDir("eval-dup-bot");
            var dupRegistry = CultDocumentRegistry.ForTypes(ValhallaDocuments.AllTypes);
            using (var rawCache = new CultCache(dupRegistry, CultCacheMessagePack.CreateCodec(dupRegistry)))
            using (var backing = new DirectoryMessagePackBackingStore(Path.Combine(dupDir, "valhalla.cc")))
            {
                rawCache.AddBackingStore(backing);
                var runKey = new CultRecordKey(ValhallaKeyEncoding.RunSummaryKey("v1", "duelist", "eval-dup-bot"));
                var telKey = new CultRecordKey(ValhallaKeyEncoding.RunTelemetryKey("v1", "duelist", "eval-dup-bot"));
                rawCache.Commit(batch =>
                {
                    batch.Upsert(new ValhallaRunSummaryDocument
                    {
                        RunId = "eval-dup-bot",
                        TimestampUtcTicks = ts.UtcTicks,
                        Track = (int)BenchmarkTrack.Eval,
                        VerseId = "v1",
                        LeagueId = "duelist",
                        VerseRev = 1,
                        CodeRev = "c1",
                        CatalogRev = "k1",
                        OntologyDigest = Sha("ont"),
                        HostClass = hc.ToString(),
                        CpuBudgetMs = 10.0,
                        CpuPolicy = (int)CpuBudgetPolicy.ForfeitSide,
                        FixtureCount = 1,
                        SeedCount = 1,
                        Mirrors = 1,
                        Leaderboard = new List<ValhallaLeaderboardEntryDto>
                        {
                            new ValhallaLeaderboardEntryDto { ElementId = "c1#1", ElementKey = "c1#1", BotId = "c1", ArchitectureId = "arch", StrategyId = "strat", SourceKind = (int)SubmissionKind.BuiltIn, SourceSha256 = Sha("c1"), Status = (int)CompetitorStatus.Ok },
                            new ValhallaLeaderboardEntryDto { ElementId = "c1#2", ElementKey = "c1#2", BotId = "c1", ArchitectureId = "arch", StrategyId = "strat", SourceKind = (int)SubmissionKind.BuiltIn, SourceSha256 = Sha("c1"), Status = (int)CompetitorStatus.Ok }
                        }
                    }, new CultRecordHandle<ValhallaRunSummaryDocument>(runKey));
                    batch.Upsert(new ValhallaRunTelemetryDocument
                    {
                        VerseId = "v1",
                        LeagueId = "duelist",
                        RunId = "eval-dup-bot",
                        Fixtures = new List<ValhallaFixtureDto>
                        {
                            new ValhallaFixtureDto { ElementId = "000000", ElementKey = "000000", FixtureIndex = 0, ScenarioId = "scen", Seed = 1, EndReason = (int)MatchEndReason.Completed, TickCount = 2 }
                        }
                    }, new CultRecordHandle<ValhallaRunTelemetryDocument>(telKey));
                });
            }
            using (var dupStore = new CultCacheValhallaStore(dupDir, readOnly: false, clock: () => ts))
            {
                var dupBotChamp = new ChampionSlot("v1", "duelist", "arch", "strat", "c1", hc, 1, "c1", "k1", Sha("ont"), Sha("c1"), ts.AddMinutes(1), "eval-dup-bot", 3.5, 1250.0, 26.0, 7.5);
                Assert.Throws<InvalidOperationException>(() =>
                    dupStore.TryPromoteChampion("v1", "duelist", "arch", "strat", dupBotChamp, expectedIncumbentBotId: null,
                        new HypothesisRecord("h-dup-bot", "v1", "duelist", ts, "t", "s", "c1", null, "eval-dup-bot", true, "ok")));
            }

            // 5. Persisted retired SourceKind = 1 in CultCache fails closed with InvalidDataException
            string legacyDir = NewStoreDir("legacy-sourcekind-1");
            var registry = CultDocumentRegistry.ForTypes(ValhallaDocuments.AllTypes);
            using (var rawCache = new CultCache(registry, CultCacheMessagePack.CreateCodec(registry)))
            using (var backing = new DirectoryMessagePackBackingStore(Path.Combine(legacyDir, "valhalla.cc")))
            {
                rawCache.AddBackingStore(backing);
                var legacyKey = new CultRecordKey(ValhallaKeyEncoding.CandidateKey("v1", "duelist", "legacy_dll_bot"));
                rawCache.Commit(batch =>
                {
                    batch.Upsert(new ValhallaCandidateDocument
                    {
                        VerseId = "v1",
                        LeagueId = "duelist",
                        BotId = "legacy_dll_bot",
                        ArchitectureId = "arch",
                        StrategyId = "strat",
                        SourceKind = 1,
                        SourceSha256 = Sha("legacy_dll_bot"),
                        Notes = "retired",
                        CreatedUtcTicks = ts.UtcTicks,
                        CreatedOffsetMinutes = 0
                    }, new CultRecordHandle<ValhallaCandidateDocument>(legacyKey));
                });
            }

            using var legacyStore = new CultCacheValhallaStore(legacyDir, readOnly: true);
            Assert.Throws<InvalidDataException>(() => legacyStore.GetCandidate("v1", "duelist", "legacy_dll_bot"));
        }

        [Test]
        public void R4_TryPromoteChampion_ClosesSplitAuthority_EmptySlotHistory_AndProvenanceScoreParity()
        {
            string dir = NewStoreDir("r4-promote-guards");
            var ts = new DateTimeOffset(2027, 1, 2, 1, 0, 0, TimeSpan.Zero);
            var hc = HostDeterminismClass.Parse("net10-win-x64");
            using var store = new CultCacheValhallaStore(dir, readOnly: false, clock: () => ts);

            store.SaveRun(CreateSampleRun("v1", "duelist", "eval-ok", ts, withReplay: false, botA: "cand", botB: "inc"));
            store.SaveRun(CreateSampleRun("v1", "duelist", "eval-adv", ts, withReplay: false, botA: "cand", botB: "inc", cpuPolicy: CpuBudgetPolicy.Advisory));
            store.SaveRun(CreateSampleRun("v1", "duelist", "eval-zero-cpu", ts, withReplay: false, botA: "cand", botB: "inc", cpuBudgetMs: 0.0));
            store.SaveRun(CreateSampleRun("v1", "duelist", "eval-loser", ts, withReplay: false, botA: "inc", botB: "cand"));

            // 1. Self-promotion rejected
            var selfChamp = new ChampionSlot("v1", "duelist", "arch", "strat", "inc", hc, 1, "c1", "k1", Sha("ont"), Sha("inc"), ts, "eval-loser", 3.5, 1250.0, 26.0, 7.5);
            Assert.Throws<ArgumentException>(() =>
                store.TryPromoteChampion("v1", "duelist", "arch", "strat", selfChamp, "inc",
                    new HypothesisRecord("h-self", "v1", "duelist", ts, "self", "s", "inc", "inc", "eval-loser", true, "ok")));

            // 2. ConservativeScore != Mu - 3 * Sigma on nextChampion rejected
            var badSelfScore = new ChampionSlot("v1", "duelist", "arch", "strat", "cand", hc, 1, "c1", "k1", Sha("ont"), Sha("cand"), ts, "eval-ok", 99.0, 1250.0, 26.0, 7.5);
            Assert.Throws<ArgumentException>(() =>
                store.TryPromoteChampion("v1", "duelist", "arch", "strat", badSelfScore, null,
                    new HypothesisRecord("h-bad-self-score", "v1", "duelist", ts, "t", "s", "cand", null, "eval-ok", true, "ok")));

            // 3. Mismatched HostClass, VerseRev, CodeRev, CatalogRev rejected
            Assert.Throws<InvalidOperationException>(() =>
                store.TryPromoteChampion("v1", "duelist", "arch", "strat",
                    new ChampionSlot("v1", "duelist", "arch", "strat", "cand", HostDeterminismClass.Parse("net10-linux-x64"), 1, "c1", "k1", Sha("ont"), Sha("cand"), ts, "eval-ok", 3.5, 1250.0, 26.0, 7.5),
                    null, new HypothesisRecord("h-hc", "v1", "duelist", ts, "t", "s", "cand", null, "eval-ok", true, "ok")));
            Assert.Throws<InvalidOperationException>(() =>
                store.TryPromoteChampion("v1", "duelist", "arch", "strat",
                    new ChampionSlot("v1", "duelist", "arch", "strat", "cand", hc, 99, "c1", "k1", Sha("ont"), Sha("cand"), ts, "eval-ok", 3.5, 1250.0, 26.0, 7.5),
                    null, new HypothesisRecord("h-vrev", "v1", "duelist", ts, "t", "s", "cand", null, "eval-ok", true, "ok")));
            Assert.Throws<InvalidOperationException>(() =>
                store.TryPromoteChampion("v1", "duelist", "arch", "strat",
                    new ChampionSlot("v1", "duelist", "arch", "strat", "cand", hc, 1, "other-code", "k1", Sha("ont"), Sha("cand"), ts, "eval-ok", 3.5, 1250.0, 26.0, 7.5),
                    null, new HypothesisRecord("h-crev", "v1", "duelist", ts, "t", "s", "cand", null, "eval-ok", true, "ok")));
            Assert.Throws<InvalidOperationException>(() =>
                store.TryPromoteChampion("v1", "duelist", "arch", "strat",
                    new ChampionSlot("v1", "duelist", "arch", "strat", "cand", hc, 1, "c1", "other-cat", Sha("ont"), Sha("cand"), ts, "eval-ok", 3.5, 1250.0, 26.0, 7.5),
                    null, new HypothesisRecord("h-krev", "v1", "duelist", ts, "t", "s", "cand", null, "eval-ok", true, "ok")));

            // 4. Advisory / unbounded CPU run rejected
            Assert.Throws<InvalidOperationException>(() =>
                store.TryPromoteChampion("v1", "duelist", "arch", "strat",
                    new ChampionSlot("v1", "duelist", "arch", "strat", "cand", hc, 1, "c1", "k1", Sha("ont"), Sha("cand"), ts, "eval-adv", 3.5, 1250.0, 26.0, 7.5),
                    null, new HypothesisRecord("h-adv", "v1", "duelist", ts, "t", "s", "cand", null, "eval-adv", true, "ok")));
            Assert.Throws<InvalidOperationException>(() =>
                store.TryPromoteChampion("v1", "duelist", "arch", "strat",
                    new ChampionSlot("v1", "duelist", "arch", "strat", "cand", hc, 1, "c1", "k1", Sha("ont"), Sha("cand"), ts, "eval-zero-cpu", 3.5, 1250.0, 26.0, 7.5),
                    null, new HypothesisRecord("h-zcpu", "v1", "duelist", ts, "t", "s", "cand", null, "eval-zero-cpu", true, "ok")));

            // 5. Mismatched ratings vs evalEntry rejected (Elo, Mu, Sigma, ConservativeScore)
            Assert.Throws<InvalidOperationException>(() =>
                store.TryPromoteChampion("v1", "duelist", "arch", "strat",
                    new ChampionSlot("v1", "duelist", "arch", "strat", "cand", hc, 1, "c1", "k1", Sha("ont"), Sha("cand"), ts, "eval-ok", 3.5, 9999.0, 26.0, 7.5),
                    null, new HypothesisRecord("h-elo", "v1", "duelist", ts, "t", "s", "cand", null, "eval-ok", true, "ok")));
            Assert.Throws<InvalidOperationException>(() =>
                store.TryPromoteChampion("v1", "duelist", "arch", "strat",
                    new ChampionSlot("v1", "duelist", "arch", "strat", "cand", hc, 1, "c1", "k1", Sha("ont"), Sha("cand"), ts, "eval-ok", 5.0, 1250.0, 29.0, 8.0),
                    null, new HypothesisRecord("h-mu", "v1", "duelist", ts, "t", "s", "cand", null, "eval-ok", true, "ok")));

            // 6. Mismatched ArchitectureId/StrategyId vs evalEntry rejected
            Assert.Throws<InvalidOperationException>(() =>
                store.TryPromoteChampion("v1", "duelist", "other-arch", "strat",
                    new ChampionSlot("v1", "duelist", "other-arch", "strat", "cand", hc, 1, "c1", "k1", Sha("ont"), Sha("cand"), ts, "eval-ok", 3.5, 1250.0, 26.0, 7.5),
                    null, new HypothesisRecord("h-arch", "v1", "duelist", ts, "t", "s", "cand", null, "eval-ok", true, "ok")));

            // 7. Hypothesis invariants: Accepted != true, CandidateBotId mismatch, IncumbentBotId mismatch, EvalRunId mismatch
            var okCandSlot = new ChampionSlot("v1", "duelist", "arch", "strat", "cand", hc, 1, "c1", "k1", Sha("ont"), Sha("cand"), ts, "eval-ok", 3.5, 1250.0, 26.0, 7.5);
            Assert.Throws<InvalidOperationException>(() =>
                store.TryPromoteChampion("v1", "duelist", "arch", "strat", okCandSlot, null,
                    new HypothesisRecord("h-unacc", "v1", "duelist", ts, "t", "s", "cand", null, "eval-ok", false, "rejected")));
            Assert.Throws<InvalidOperationException>(() =>
                store.TryPromoteChampion("v1", "duelist", "arch", "strat", okCandSlot, null,
                    new HypothesisRecord("h-nullacc", "v1", "duelist", ts, "t", "s", "cand", null, "eval-ok", null, "pending")));
            Assert.Throws<InvalidOperationException>(() =>
                store.TryPromoteChampion("v1", "duelist", "arch", "strat", okCandSlot, null,
                    new HypothesisRecord("h-badcand", "v1", "duelist", ts, "t", "s", "someone-else", null, "eval-ok", true, "ok")));
            Assert.Throws<InvalidOperationException>(() =>
                store.TryPromoteChampion("v1", "duelist", "arch", "strat", okCandSlot, null,
                    new HypothesisRecord("h-badinc", "v1", "duelist", ts, "t", "s", "cand", "inc", "eval-ok", true, "ok")));
            Assert.Throws<InvalidOperationException>(() =>
                store.TryPromoteChampion("v1", "duelist", "arch", "strat", okCandSlot, null,
                    new HypothesisRecord("h-badrun", "v1", "duelist", ts, "t", "s", "cand", null, "other-run", true, "ok")));

            // 8. Candidate spec mismatch (SourceSha256, SourceKind, ArchitectureId/StrategyId) rejected
            string dsl = "rule a:\n  hold()\n";
            store.SaveCandidate(new BotCandidateSpec("cand_dsl_mismatch", "v1", "duelist", "arch", "strat", SubmissionKind.PolicyDsl, BotEntryMeta.ComputePolicyDslHash(dsl), ts, dsl, "notes", Sha("ont")));
            store.SaveRun(CreateSampleRun("v1", "duelist", "eval-builtin-for-dsl-cand", ts, withReplay: false, botA: "cand_dsl_mismatch", botB: "inc"));
            Assert.Throws<InvalidOperationException>(() =>
                store.TryPromoteChampion("v1", "duelist", "arch", "strat",
                    new ChampionSlot("v1", "duelist", "arch", "strat", "cand_dsl_mismatch", hc, 1, "c1", "k1", Sha("ont"), Sha("cand_dsl_mismatch"), ts, "eval-builtin-for-dsl-cand", 3.5, 1250.0, 26.0, 7.5),
                    null, new HypothesisRecord("h-cand-kind", "v1", "duelist", ts, "t", "s", "cand_dsl_mismatch", null, "eval-builtin-for-dsl-cand", true, "ok")));

            // 9. Empty-slot history fabrication is ignored: fresh empty slot records ONLY 1 history entry from nextChampion
            var fabricatedEmptySlotHistory = new[]
            {
                new ChampionHistoryEntry(1, ts.AddMinutes(-10), ts.AddMinutes(-5), "ghost1", "fake-run-1", Sha("g1"), 1.0, 1200.0, 25.0, 8.0),
                new ChampionHistoryEntry(2, ts.AddMinutes(-5), null, "ghost2", "fake-run-2", Sha("g2"), 2.0, 1220.0, 25.5, 7.8)
            };
            var emptySlotChamp = new ChampionSlot("v1", "duelist", "arch", "strat", "cand", hc, 1, "c1", "k1", Sha("ont"), Sha("cand"), ts, "eval-ok", 3.5, 1250.0, 26.0, 7.5, fabricatedEmptySlotHistory);
            store.TryPromoteChampion("v1", "duelist", "arch", "strat", emptySlotChamp, null,
                new HypothesisRecord("h-empty-ok", "v1", "duelist", ts, "t", "s", "cand", null, "eval-ok", true, "ok")).Should().BeTrue();
            ChampionSlot storedFirst = store.GetRoster("v1", "duelist").Champions.Single();
            storedFirst.History.Should().HaveCount(1);
            storedFirst.History[0].Sequence.Should().Be(1);
            storedFirst.History[0].BotId.Should().Be("cand");
            storedFirst.History[0].EvalRunId.Should().Be("eval-ok");
            storedFirst.History[0].ReplacedUtc.Should().BeNull();

            // 10. Incumbent participation & score comparison when expectedIncumbentBotId != null
            store.SaveRun(CreateSampleRun("v1", "duelist", "eval-no-cand-vs-inc", ts, withReplay: false, botA: "challenger2", botB: "other_bot"));
            Assert.Throws<InvalidOperationException>(() =>
                store.TryPromoteChampion("v1", "duelist", "arch", "strat",
                    new ChampionSlot("v1", "duelist", "arch", "strat", "challenger2", hc, 1, "c1", "k1", Sha("ont"), Sha("challenger2"), ts.AddMinutes(1), "eval-no-cand-vs-inc", 3.5, 1250.0, 26.0, 7.5),
                    "cand", new HypothesisRecord("h-no-inc", "v1", "duelist", ts, "t", "s", "challenger2", "cand", "eval-no-cand-vs-inc", true, "ok")));

            store.SaveRun(CreateSampleRun("v1", "duelist", "eval-cand-beats-chal2", ts, withReplay: false, botA: "cand", botB: "challenger2"));
            Assert.Throws<InvalidOperationException>(() =>
                store.TryPromoteChampion("v1", "duelist", "arch", "strat",
                    new ChampionSlot("v1", "duelist", "arch", "strat", "challenger2", hc, 1, "c1", "k1", Sha("ont"), Sha("challenger2"), ts.AddMinutes(1), "eval-cand-beats-chal2", 1.5, 1150.0, 24.0, 7.5),
                    "cand", new HypothesisRecord("h-lower-score", "v1", "duelist", ts, "t", "s", "challenger2", "cand", "eval-cand-beats-chal2", true, "ok")));

            // 11. Custom OpenSkillConfig round-trips through CultCacheValhallaStore
            var customOs = new OpenSkillConfig(initialMu: 40.0, initialSigma: 9.0, beta: 4.5, tau: 0.02, kappa: 0.005, eloScale: 25.0, baselineElo: 1500.0);
            BenchmarkRunResult baseRun = CreateSampleRun("v1", "duelist", "eval-custom-os", ts, withReplay: false, botA: "cand", botB: "inc");
            var customOsRun = new BenchmarkRunResult(
                new BenchmarkRunMetadata(
                    "eval-custom-os", ts, BenchmarkTrack.Eval, "v1", "duelist", 1, "c1", "k1", Sha("ont"), hc,
                    10.0, CpuBudgetPolicy.ForfeitSide, baseRun.Metadata.Roster, null, 1, 1, 1, openSkillConfig: customOs),
                baseRun.Leaderboard, baseRun.Fixtures, baseRun.SubmissionHashesByBotId, baseRun.Warnings);
            store.SaveRun(customOsRun);
            BenchmarkRunResult? loadedCustomOs = store.GetRun("v1", "duelist", "eval-custom-os");
            loadedCustomOs.Should().NotBeNull();
            loadedCustomOs!.Metadata.OpenSkillConfig.Should().Be(customOs);

            // 12. Incumbent impersonation (wrong SourceSha256 / lineage / Status / ratings) & cross-provenance checks
            // Current champion in (v1, duelist, arch, strat) is "cand" with SourceSha256 = Sha("cand"), hc, VerseRev=1, CodeRev="c1", CatalogRev="k1", OntologyDigest=Sha("ont"), EvalRunId="eval-ok".
            BenchmarkRunResult baseImpersonate = CreateSampleRun("v1", "duelist", "eval-impersonate-sha", ts, withReplay: false, botA: "challenger3", botB: "cand");
            LeaderboardEntry[] impersonateLb = baseImpersonate.Leaderboard.Select(e => e.BotId == "cand"
                ? new LeaderboardEntry("cand", e.ArchitectureId, e.StrategyId, e.SourceKind, Sha("forged-incumbent-sha"),
                    e.Status, e.Matches, e.Wins, e.Losses, e.Draws, e.Disqualified, e.Faulted, e.DecisionCalls,
                    e.AvgCpuMs, e.MaxCpuMs, e.ConservativeScore, e.Elo, e.Mu, e.Sigma, e.RoleCounts, e.Metrics)
                : e).ToArray();
            store.SaveRun(new BenchmarkRunResult(baseImpersonate.Metadata, impersonateLb, baseImpersonate.Fixtures,
                new Dictionary<string, string>(StringComparer.Ordinal) { ["challenger3"] = Sha("challenger3"), ["cand"] = Sha("forged-incumbent-sha") },
                baseImpersonate.Warnings));
            var chal3Ex = Assert.Throws<InvalidOperationException>(() =>
                store.TryPromoteChampion("v1", "duelist", "arch", "strat",
                    new ChampionSlot("v1", "duelist", "arch", "strat", "challenger3", hc, 1, "c1", "k1", Sha("ont"), Sha("challenger3"), ts.AddMinutes(1), "eval-impersonate-sha", 3.5, 1250.0, 26.0, 7.5),
                    "cand", new HypothesisRecord("h-imp-sha", "v1", "duelist", ts, "t", "s", "challenger3", "cand", "eval-impersonate-sha", true, "ok")));
            chal3Ex!.Message.Should().Contain("SourceSha256");

            // Cross-provenance: HostClass mismatch & VerseRev mismatch against currentChamp
            var otherHc = HostDeterminismClass.Parse("net10-linux-x64");
            store.SaveRun(CreateSampleRun("v1", "duelist", "eval-other-hc", ts, withReplay: false, botA: "challenger3", botB: "cand", hostClass: otherHc));
            var hcEx = Assert.Throws<InvalidOperationException>(() =>
                store.TryPromoteChampion("v1", "duelist", "arch", "strat",
                    new ChampionSlot("v1", "duelist", "arch", "strat", "challenger3", otherHc, 1, "c1", "k1", Sha("ont"), Sha("challenger3"), ts.AddMinutes(1), "eval-other-hc", 3.5, 1250.0, 26.0, 7.5),
                    "cand", new HypothesisRecord("h-cross-hc", "v1", "duelist", ts, "t", "s", "challenger3", "cand", "eval-other-hc", true, "ok")));
            hcEx!.Message.Should().Contain("HostClass");

            BenchmarkRunResult baseRev2 = CreateSampleRun("v1", "duelist", "eval-rev2", ts, withReplay: false, botA: "challenger3", botB: "cand");
            store.SaveRun(new BenchmarkRunResult(
                new BenchmarkRunMetadata("eval-rev2", ts, BenchmarkTrack.Eval, "v1", "duelist", 2, "c1", "k1", Sha("ont"), hc, 10.0, CpuBudgetPolicy.ForfeitSide, baseRev2.Metadata.Roster, null, 1, 1, 1),
                baseRev2.Leaderboard, baseRev2.Fixtures, baseRev2.SubmissionHashesByBotId, baseRev2.Warnings));
            var vrevEx = Assert.Throws<InvalidOperationException>(() =>
                store.TryPromoteChampion("v1", "duelist", "arch", "strat",
                    new ChampionSlot("v1", "duelist", "arch", "strat", "challenger3", hc, 2, "c1", "k1", Sha("ont"), Sha("challenger3"), ts.AddMinutes(1), "eval-rev2", 3.5, 1250.0, 26.0, 7.5),
                    "cand", new HypothesisRecord("h-cross-vrev", "v1", "duelist", ts, "t", "s", "challenger3", "cand", "eval-rev2", true, "ok")));
            vrevEx!.Message.Should().Contain("VerseRev");

            // 13. Empty eval (FixtureCount == 0), zero-match, and Disqualified > 0 summary rejection
            BenchmarkRunResult emptyMetaTemplate = CreateSampleRun("v1", "duelist", "eval-zero-fx", ts, withReplay: false, botA: "zero_fx_cand", botB: "cand");
            store.SaveRun(new BenchmarkRunResult(
                new BenchmarkRunMetadata("eval-zero-fx", ts, BenchmarkTrack.Eval, "v1", "duelist", 1, "c1", "k1", Sha("ont"), hc, 10.0, CpuBudgetPolicy.ForfeitSide, emptyMetaTemplate.Metadata.Roster, null, 0, 0, 1),
                emptyMetaTemplate.Leaderboard, Array.Empty<MatchFixtureResult>(), emptyMetaTemplate.SubmissionHashesByBotId, Array.Empty<string>()));
            Assert.Throws<InvalidOperationException>(() =>
                store.TryPromoteChampion("v1", "duelist", "arch", "strat",
                    new ChampionSlot("v1", "duelist", "arch", "strat", "zero_fx_cand", hc, 1, "c1", "k1", Sha("ont"), Sha("zero_fx_cand"), ts.AddMinutes(1), "eval-zero-fx", 3.5, 1250.0, 26.0, 7.5),
                    "cand", new HypothesisRecord("h-zero-fx", "v1", "duelist", ts, "t", "s", "zero_fx_cand", "cand", "eval-zero-fx", true, "ok")));

            BenchmarkRunResult zeroMatchTemplate = CreateSampleRun("v1", "duelist", "eval-zero-matches", ts, withReplay: false, botA: "zm_cand", botB: "cand");
            LeaderboardEntry[] zmLb = zeroMatchTemplate.Leaderboard.Select(e => e.BotId == "zm_cand"
                ? new LeaderboardEntry("zm_cand", e.ArchitectureId, e.StrategyId, e.SourceKind, e.SourceSha256,
                    CompetitorStatus.Ok, 0, 0, 0, 0, 0, 0, 2, e.AvgCpuMs, e.MaxCpuMs, e.ConservativeScore, e.Elo, e.Mu, e.Sigma, e.RoleCounts, e.Metrics)
                : e).ToArray();
            store.SaveRun(new BenchmarkRunResult(zeroMatchTemplate.Metadata, zmLb, zeroMatchTemplate.Fixtures, zeroMatchTemplate.SubmissionHashesByBotId, zeroMatchTemplate.Warnings));
            Assert.Throws<InvalidOperationException>(() =>
                store.TryPromoteChampion("v1", "duelist", "arch", "strat",
                    new ChampionSlot("v1", "duelist", "arch", "strat", "zm_cand", hc, 1, "c1", "k1", Sha("ont"), Sha("zm_cand"), ts.AddMinutes(1), "eval-zero-matches", 3.5, 1250.0, 26.0, 7.5),
                    "cand", new HypothesisRecord("h-zero-m", "v1", "duelist", ts, "t", "s", "zm_cand", "cand", "eval-zero-matches", true, "ok")));

            BenchmarkRunResult dqTemplate = CreateSampleRun("v1", "duelist", "eval-dq-cand", ts, withReplay: false, botA: "dq_cand", botB: "cand");
            LeaderboardEntry[] dqLb = dqTemplate.Leaderboard.Select(e => e.BotId == "dq_cand"
                ? new LeaderboardEntry("dq_cand", e.ArchitectureId, e.StrategyId, e.SourceKind, e.SourceSha256,
                    CompetitorStatus.Ok, 1, 1, 0, 0, disqualified: 1, 0, 2, e.AvgCpuMs, e.MaxCpuMs, e.ConservativeScore, e.Elo, e.Mu, e.Sigma, e.RoleCounts, e.Metrics)
                : e).ToArray();
            store.SaveRun(new BenchmarkRunResult(dqTemplate.Metadata, dqLb, dqTemplate.Fixtures, dqTemplate.SubmissionHashesByBotId, dqTemplate.Warnings));
            Assert.Throws<InvalidOperationException>(() =>
                store.TryPromoteChampion("v1", "duelist", "arch", "strat",
                    new ChampionSlot("v1", "duelist", "arch", "strat", "dq_cand", hc, 1, "c1", "k1", Sha("ont"), Sha("dq_cand"), ts.AddMinutes(1), "eval-dq-cand", 3.5, 1250.0, 26.0, 7.5),
                    "cand", new HypothesisRecord("h-dq-cand", "v1", "duelist", ts, "t", "s", "dq_cand", "cand", "eval-dq-cand", true, "ok")));
        }

        [Test]
        public void R4_Legacy23SlotRunSummary_LoadsSoftMigratedAndPromotesCleanly()
        {
            string legacyDir = NewStoreDir("legacy-23-slot-summary");
            var ts = new DateTimeOffset(2027, 1, 2, 3, 0, 0, TimeSpan.Zero);
            var hc = HostDeterminismClass.Parse("net10-win-x64");

            var legacyTypes = ValhallaDocuments.AllTypes
                .Where(t => t != typeof(ValhallaRunSummaryDocument))
                .Append(typeof(Legacy23SlotRunSummaryDocument))
                .ToArray();
            var legacyRegistry = CultDocumentRegistry.ForTypes(legacyTypes);
            using (var rawCache = new CultCache(legacyRegistry, CultCacheMessagePack.CreateCodec(legacyRegistry)))
            using (var backing = new DirectoryMessagePackBackingStore(Path.Combine(legacyDir, "valhalla.cc")))
            {
                rawCache.AddBackingStore(backing);
                var runKey = new CultRecordKey(ValhallaKeyEncoding.RunSummaryKey("v1", "duelist", "legacy-run-23"));
                var telKey = new CultRecordKey(ValhallaKeyEncoding.RunTelemetryKey("v1", "duelist", "legacy-run-23"));
                rawCache.Commit(batch =>
                {
                    batch.Upsert(new Legacy23SlotRunSummaryDocument
                    {
                        RunId = "legacy-run-23",
                        TimestampUtcTicks = ts.UtcTicks,
                        TimestampOffsetMinutes = 0,
                        Track = (int)BenchmarkTrack.Eval,
                        VerseId = "v1",
                        LeagueId = "duelist",
                        VerseRev = 1,
                        CodeRev = "c1",
                        CatalogRev = "k1",
                        OntologyDigest = Sha("ont"),
                        HostClass = hc.ToString(),
                        CpuBudgetMs = 10.0,
                        CpuPolicy = (int)CpuBudgetPolicy.ForfeitSide,
                        RosterSides = new List<ValhallaSideSpecDto>
                        {
                            new ValhallaSideSpecDto { ElementId = "0000", ElementKey = "0000", SideIndex = 0, RoleId = "contender", UnitCount = 1 },
                            new ValhallaSideSpecDto { ElementId = "0001", ElementKey = "0001", SideIndex = 1, RoleId = "contender", UnitCount = 1 }
                        },
                        FixtureCount = 1,
                        SeedCount = 1,
                        Mirrors = 1,
                        Leaderboard = new List<ValhallaLeaderboardEntryDto>
                        {
                            new ValhallaLeaderboardEntryDto
                            {
                                ElementId = "legacy_cand", ElementKey = "legacy_cand", BotId = "legacy_cand",
                                ArchitectureId = "arch", StrategyId = "strat", SourceKind = (int)SubmissionKind.BuiltIn,
                                SourceSha256 = Sha("legacy_cand"), Status = (int)CompetitorStatus.Ok,
                                Matches = 1, Wins = 1, DecisionCalls = 2,
                                ConservativeScore = 3.5, Elo = 1250.0, Mu = 26.0, Sigma = 7.5,
                                RoleCounts = new List<ValhallaRoleCountDto> { new ValhallaRoleCountDto { ElementId = "contender", ElementKey = "contender", RoleId = "contender", Count = 1 } }
                            }
                        },
                        SubmissionHashes = new List<ValhallaStringHashEntryDto>
                        {
                            new ValhallaStringHashEntryDto { ElementId = "legacy_cand", ElementKey = "legacy_cand", BotId = "legacy_cand", Sha256 = Sha("legacy_cand") }
                        },
                        CpuWarmupCalls = 0,
                        CpuConsecutiveViolationsToForfeit = 1
                    }, new CultRecordHandle<Legacy23SlotRunSummaryDocument>(runKey));

                    batch.Upsert(new ValhallaRunTelemetryDocument
                    {
                        VerseId = "v1",
                        LeagueId = "duelist",
                        RunId = "legacy-run-23",
                        Fixtures = new List<ValhallaFixtureDto>
                        {
                            new ValhallaFixtureDto
                            {
                                ElementId = "000000", ElementKey = "000000", FixtureIndex = 0, ScenarioId = "scen", Seed = 7,
                                EndReason = (int)MatchEndReason.Completed, SimTime = 0.2, TickCount = 2, FinalDigest = 99UL,
                                SideResults = new List<ValhallaFixtureSlotDto>
                                {
                                    new ValhallaFixtureSlotDto { ElementId = "0000", ElementKey = "0000", SideId = 0, RoleId = "contender", UnitCount = 1, BotId = "legacy_cand", Rank = 1, DecisionCalls = 2 }
                                }
                            }
                        }
                    }, new CultRecordHandle<ValhallaRunTelemetryDocument>(telKey));
                });
            }

            using var migratedStore = new CultCacheValhallaStore(legacyDir, readOnly: false, clock: () => ts);
            BenchmarkRunResult? loaded = migratedStore.GetRun("v1", "duelist", "legacy-run-23");
            loaded.Should().NotBeNull();
            loaded!.Metadata.OpenSkillConfig.Should().BeNull();
            migratedStore.ListRunSummaries("v1", "duelist").Should().ContainSingle(m => m.RunId == "legacy-run-23");
            migratedStore.TryPromoteChampion(
                "v1", "duelist", "arch", "strat",
                new ChampionSlot("v1", "duelist", "arch", "strat", "legacy_cand", hc, 1, "c1", "k1", Sha("ont"), Sha("legacy_cand"), ts, "legacy-run-23", 3.5, 1250.0, 26.0, 7.5),
                expectedIncumbentBotId: null,
                new HypothesisRecord("h-legacy-23", "v1", "duelist", ts, "promote legacy", "sum", "legacy_cand", null, "legacy-run-23", true, "ok"))
                .Should().BeTrue();
        }

        [CultDocument("valhalla.run_summary", "v1")]
        [MessagePackObject]
        public sealed class Legacy23SlotRunSummaryDocument
        {
            [Key(0), CultRole] public string RunId { get; set; } = string.Empty;
            [Key(1)] public long TimestampUtcTicks { get; set; }
            [Key(2)] public int TimestampOffsetMinutes { get; set; }
            [Key(3)] public int Track { get; set; }
            [Key(4), CultRole] public string VerseId { get; set; } = string.Empty;
            [Key(5), CultRole] public string LeagueId { get; set; } = string.Empty;
            [Key(6)] public int VerseRev { get; set; }
            [Key(7)] public string CodeRev { get; set; } = string.Empty;
            [Key(8)] public string CatalogRev { get; set; } = string.Empty;
            [Key(9)] public string OntologyDigest { get; set; } = string.Empty;
            [Key(10)] public string HostClass { get; set; } = string.Empty;
            [Key(11)] public double CpuBudgetMs { get; set; }
            [Key(12)] public int CpuPolicy { get; set; }
            [Key(13)] public List<ValhallaSideSpecDto> RosterSides { get; set; } = new List<ValhallaSideSpecDto>();
            [Key(14)] public string? AnchorBotId { get; set; }
            [Key(15)] public int FixtureCount { get; set; }
            [Key(16)] public int SeedCount { get; set; }
            [Key(17)] public int Mirrors { get; set; }
            [Key(18)] public List<ValhallaLeaderboardEntryDto> Leaderboard { get; set; } = new List<ValhallaLeaderboardEntryDto>();
            [Key(19)] public List<ValhallaStringHashEntryDto> SubmissionHashes { get; set; } = new List<ValhallaStringHashEntryDto>();
            [Key(20)] public List<ValhallaWarningDto> Warnings { get; set; } = new List<ValhallaWarningDto>();
            [Key(21)] public int CpuWarmupCalls { get; set; }
            [Key(22)] public int? CpuConsecutiveViolationsToForfeit { get; set; }
        }
    }
}
