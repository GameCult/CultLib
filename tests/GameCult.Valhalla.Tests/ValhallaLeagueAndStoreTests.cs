using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using FluentAssertions;
using GameCult.Valhalla.Caching;
using NUnit.Framework;

namespace GameCult.Valhalla.Tests
{
    [TestFixture]
    public sealed class ValhallaLeagueAndStoreTests
    {
        private string _tempDir = null!;

        [SetUp]
        public void SetUp()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "valhalla_store_tests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(_tempDir))
            {
                try { Directory.Delete(_tempDir, recursive: true); } catch { }
            }
        }

        [Test]
        public void LeagueModels_SlotKey_And_ValidationInvariants()
        {
            var candidate = new BotCandidateSpec(
                verseId: "arena-v1",
                botId: "bot_alpha_v2",
                architectureId: "policy_dsl",
                strategyId: "kiter",
                sourceKind: SubmissionKind.PolicyDsl,
                sourceSha256: "0123456789abcdef0123456789abcdef",
                sourcePayload: "rule a:\n  hold()\n",
                parentChampionId: "bot_alpha_v1",
                hypothesis: "Hold tighter range",
                authorAgent: "agent-a",
                createdUtc: "2026-12-23T00:00:00Z");

            candidate.SlotKey.Should().Be("policy_dsl__kiter");

            Action badVerse = () => new BotCandidateSpec(
                " ", "bot", "arch", "strat", SubmissionKind.PolicyDsl, "abc", "src");
            badVerse.Should().Throw<ArgumentException>();
        }

        [Test]
        public void PromotionGate_EnforcesAllGuards_And_PromotesOnCleanEval()
        {
            BotCandidateSpec candidate = MakeCandidate("verse-a", "cand_v2", "policy", "agro");
            ChampionSlot incumbent = MakeChampion("verse-a", "inc_v1", "policy", "agro", cons: 10.0, elo: 1200.0);

            BenchmarkRunResult cleanEval = MakeEvalRun(
                verseId: "verse-a",
                runId: "eval-1",
                suite: BenchmarkSuite.Eval,
                strictCpu: true,
                candId: "cand_v2", candCons: 11.2, candElo: 1260.0, candMatches: 16, candDq: false,
                incId: "inc_v1", incCons: 10.0, incElo: 1200.0,
                fixtures: MakeFixtures(20, "orbit", MatchEndReason.Completed));

            // 1. VerseId mismatch
            PromotionVerdict verseMismatch = PromotionGate.Evaluate(
                MakeCandidate("verse-b", "cand_v2", "policy", "agro"),
                incumbent, cleanEval, BenchmarkSuite.Eval, strictCpu: true);
            verseMismatch.Promoted.Should().BeFalse();
            verseMismatch.Reason.Should().Contain("VerseId mismatch");

            // 2. SlotKey mismatch
            PromotionVerdict slotMismatch = PromotionGate.Evaluate(
                MakeCandidate("verse-a", "cand_v2", "policy", "defend"),
                incumbent, cleanEval, BenchmarkSuite.Eval, strictCpu: true);
            slotMismatch.Promoted.Should().BeFalse();
            slotMismatch.Reason.Should().Contain("SlotKey mismatch");

            // 3. Non-Eval suite (arg & metadata)
            PromotionVerdict devArg = PromotionGate.Evaluate(
                candidate, incumbent, cleanEval, BenchmarkSuite.Dev, strictCpu: true);
            devArg.Promoted.Should().BeFalse();
            devArg.Reason.Should().Contain("Eval suite");

            BenchmarkRunResult devMeta = MakeEvalRun(
                "verse-a", "dev-1", BenchmarkSuite.Dev, strictCpu: true,
                "cand_v2", 12.0, 1300.0, 16, false, "inc_v1", 10.0, 1200.0,
                MakeFixtures(20, "orbit", MatchEndReason.Completed));
            PromotionGate.Evaluate(candidate, incumbent, devMeta, BenchmarkSuite.Eval, strictCpu: true)
                .Promoted.Should().BeFalse();

            // 4. StrictCpu false (arg & metadata)
            PromotionGate.Evaluate(candidate, incumbent, cleanEval, BenchmarkSuite.Eval, strictCpu: false)
                .Promoted.Should().BeFalse();

            BenchmarkRunResult looseRun = MakeEvalRun(
                "verse-a", "eval-loose", BenchmarkSuite.Eval, strictCpu: false,
                "cand_v2", 12.0, 1300.0, 16, false, "inc_v1", 10.0, 1200.0,
                MakeFixtures(20, "orbit", MatchEndReason.Completed));
            PromotionGate.Evaluate(candidate, incumbent, looseRun, BenchmarkSuite.Eval, strictCpu: true)
                .Promoted.Should().BeFalse();

            // 5. Missing candidate / missing incumbent
            BenchmarkRunResult noCand = MakeEvalRun(
                "verse-a", "eval-nocand", BenchmarkSuite.Eval, strictCpu: true,
                "other", 12.0, 1300.0, 16, false, "inc_v1", 10.0, 1200.0,
                MakeFixtures(20, "orbit", MatchEndReason.Completed));
            PromotionGate.Evaluate(candidate, incumbent, noCand, BenchmarkSuite.Eval, strictCpu: true)
                .Reason.Should().Contain("not present");

            BenchmarkRunResult noInc = MakeEvalRun(
                "verse-a", "eval-noinc", BenchmarkSuite.Eval, strictCpu: true,
                "cand_v2", 12.0, 1300.0, 16, false, "other", 10.0, 1200.0,
                MakeFixtures(20, "orbit", MatchEndReason.Completed));
            PromotionGate.Evaluate(candidate, incumbent, noInc, BenchmarkSuite.Eval, strictCpu: true)
                .Reason.Should().Contain("Incumbent");

            // 6. Disqualified candidate
            BenchmarkRunResult dqRun = MakeEvalRun(
                "verse-a", "eval-dq", BenchmarkSuite.Eval, strictCpu: true,
                "cand_v2", 12.0, 1300.0, 16, true, "inc_v1", 10.0, 1200.0,
                MakeFixtures(20, "orbit", MatchEndReason.Completed));
            PromotionGate.Evaluate(candidate, incumbent, dqRun, BenchmarkSuite.Eval, strictCpu: true)
                .Disqualified.Should().BeTrue();

            // 7. MinMatches guard
            BenchmarkRunResult fewMatches = MakeEvalRun(
                "verse-a", "eval-few", BenchmarkSuite.Eval, strictCpu: true,
                "cand_v2", 12.0, 1300.0, 15, false, "inc_v1", 10.0, 1200.0,
                MakeFixtures(20, "orbit", MatchEndReason.Completed));
            PromotionGate.Evaluate(candidate, incumbent, fewMatches, BenchmarkSuite.Eval, strictCpu: true)
                .Reason.Should().Contain("Insufficient Eval matches");

            // 8. Empty fixtures
            BenchmarkRunResult emptyFixtures = MakeEvalRun(
                "verse-a", "eval-empty", BenchmarkSuite.Eval, strictCpu: true,
                "cand_v2", 12.0, 1300.0, 16, false, "inc_v1", 10.0, 1200.0,
                Array.Empty<MatchFixtureResult>());
            PromotionGate.Evaluate(candidate, incumbent, emptyFixtures, BenchmarkSuite.Eval, strictCpu: true)
                .Reason.Should().Contain("zero fixtures");

            // 9. Per-scenario completion below threshold (18/20 = 90% < 95%)
            var partialFixtures = new List<MatchFixtureResult>(MakeFixtures(18, "orbit", MatchEndReason.Completed));
            partialFixtures.AddRange(MakeFixtures(2, "orbit", MatchEndReason.Timeout, startIndex: 18));
            BenchmarkRunResult lowCompletion = MakeEvalRun(
                "verse-a", "eval-lowcomp", BenchmarkSuite.Eval, strictCpu: true,
                "cand_v2", 12.0, 1300.0, 16, false, "inc_v1", 10.0, 1200.0,
                partialFixtures);
            PromotionGate.Evaluate(candidate, incumbent, lowCompletion, BenchmarkSuite.Eval, strictCpu: true)
                .Reason.Should().Contain("Insufficient match completion");

            // 10. Missing required scenario
            PromotionVerdict missingScenario = PromotionGate.Evaluate(
                candidate, incumbent, cleanEval, BenchmarkSuite.Eval, strictCpu: true,
                requiredScenarioIds: new[] { "orbit", "asteroid_belt" });
            missingScenario.Promoted.Should().BeFalse();
            missingScenario.Reason.Should().Contain("asteroid_belt");

            // 11. Insufficient lift (0.49 < 0.50) and non-finite conservative score
            BenchmarkRunResult lowLift = MakeEvalRun(
                "verse-a", "eval-lowlift", BenchmarkSuite.Eval, strictCpu: true,
                "cand_v2", 10.49, 1210.0, 16, false, "inc_v1", 10.0, 1200.0,
                MakeFixtures(20, "orbit", MatchEndReason.Completed));
            PromotionGate.Evaluate(candidate, incumbent, lowLift, BenchmarkSuite.Eval, strictCpu: true)
                .Reason.Should().Contain("Conservative score lift");

            BenchmarkRunResult nanRun = MakeEvalRun(
                "verse-a", "eval-nan", BenchmarkSuite.Eval, strictCpu: true,
                "cand_v2", double.NaN, 1210.0, 16, false, "inc_v1", 10.0, 1200.0,
                MakeFixtures(20, "orbit", MatchEndReason.Completed));
            PromotionGate.Evaluate(candidate, incumbent, nanRun, BenchmarkSuite.Eval, strictCpu: true)
                .Promoted.Should().BeFalse();

            // 12. Clean promotion pass
            PromotionVerdict pass = PromotionGate.Evaluate(
                candidate, incumbent, cleanEval, BenchmarkSuite.Eval, strictCpu: true,
                requiredScenarioIds: new[] { "orbit" });
            pass.Promoted.Should().BeTrue();
            pass.ConservativeLift.Should().BeApproximately(1.2, 1e-12);
            pass.Reason.Should().Contain("PROMOTED on Eval");
        }

        [Test]
        public void BenchmarkReportWriter_FormatsMarkdownJsonNdjsonAndSubmissionCard()
        {
            BenchmarkRunResult run = MakeEvalRun(
                verseId: "verse-r",
                runId: "run-99",
                suite: BenchmarkSuite.Eval,
                strictCpu: true,
                candId: "cand_v2", candCons: 12.5, candElo: 1290.0, candMatches: 16, candDq: false,
                incId: "inc_v1", incCons: 10.0, incElo: 1200.0,
                fixtures: MakeFixtures(4, "gauntlet", MatchEndReason.Completed),
                candMetrics: new Dictionary<string, double> { ["zeta"] = 2.5, ["alpha"] = 1.25 },
                incMetrics: new Dictionary<string, double> { ["alpha"] = 0.75 });

            string md = BenchmarkReportWriter.FormatMarkdown(run);
            md.Should().Contain("verse `verse-r`");
            md.Should().Contain("Completion (gauntlet): `4/4` (`100.0%`)");
            md.IndexOf("| alpha |", StringComparison.Ordinal)
                .Should().BeLessThan(md.IndexOf("| zeta |", StringComparison.Ordinal));

            string jsonPath = Path.Combine(_tempDir, "out", "report.json");
            string writtenJsonPath = BenchmarkReportWriter.WriteJson(run, jsonPath);
            File.Exists(writtenJsonPath).Should().BeTrue();
            using (JsonDocument doc = JsonDocument.Parse(File.ReadAllText(writtenJsonPath)))
            {
                doc.RootElement.GetProperty("metadata").GetProperty("suite").GetString().Should().Be("Eval");
                doc.RootElement.GetProperty("leaderboard").GetArrayLength().Should().Be(2);
            }

            string ndjsonPath = Path.Combine(_tempDir, "out", "telemetry.ndjson");
            var rows = new[]
            {
                new MatchSlotTelemetryRow(
                    "verse-r", "run-99", 0, "gauntlet", 101, 1, "", 0, "cand_v2", "policy", "agro",
                    1, false, false, 120, 0.05, 0.12, 25.0, 8.33, 26.5, 7.8,
                    new Dictionary<string, double> { ["alpha"] = 1.0 })
            };
            string writtenNdjson = BenchmarkReportWriter.WriteTelemetryNdjson(rows, ndjsonPath);
            File.ReadAllLines(writtenNdjson).Should().HaveCount(1);

            // Guard short SHA-256 length (<16) without throwing
            var shortShaReport = new BenchmarkSubmissionReport(
                "sub-1", "verse-r", "cand_v2", "policy", "agro",
                BenchmarkTrack.OneShot, SubmissionKind.PolicyDsl, "abcd1234",
                BenchmarkSuite.Quick, "2026-12-23T00:00:00Z",
                1290.0, 45.0, 28.0, 5.0, 13.0, 1, 2, 75.0, 1.25, 0.05, 0.12, false, "OK",
                new Dictionary<string, double> { ["b_metric"] = 2.0, ["a_metric"] = 1.0 },
                new[] { "inc_v1" });

            string card = BenchmarkReportWriter.FormatSubmissionCardMarkdown(shortShaReport, run);
            card.Should().Contain("sha256 abcd1234");
            card.IndexOf("a_metric", StringComparison.Ordinal)
                .Should().BeLessThan(card.IndexOf("b_metric", StringComparison.Ordinal));
        }

        [Test]
        public void CultCacheValhallaStore_RoundTrips_IsolatesVerses_CasPromotes_AndRefusesReadOnly()
        {
            string storeDir = Path.Combine(_tempDir, "league_cc");

            ChampionSlot incA = MakeChampion("verse-alpha", "inc_v1", "policy", "agro", cons: 10.0, elo: 1200.0);
            ChampionSlot incB = MakeChampion("verse-beta", "inc_v1", "policy", "agro", cons: 15.0, elo: 1400.0);
            BotCandidateSpec candA = MakeCandidate("verse-alpha", "cand_v2", "policy", "agro");
            BotCandidateSpec candB = MakeCandidate("verse-beta", "cand_v2", "policy", "agro", shaOverride: "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb");

            var envelope = new ValhallaReplayEnvelope(
                verseId: "verse-alpha",
                verseRev: 1,
                codeRev: "c1",
                catalogRev: "cat1",
                scenarioId: "orbit",
                seed: 77,
                hostClass: "net10-test",
                fixedDt: 1.0 / 30.0,
                submissionHashes: new[] { "h0", "h1" },
                commandFrames: new[] { new ReplayCommandFrame(0, 0, new byte[] { 1, 2, 3 }) },
                digestFrames: new[] { new ReplayDigestFrame(0, 0xCAFEBABE12345678UL) },
                finalDigest: 0xCAFEBABE12345678UL);

            using (var store = new CultCacheValhallaStore(storeDir))
            {
                store.SaveChampion(incA);
                store.SaveChampion(incB);

                // Candidate idempotency + conflicting hash refusal
                store.SaveCandidate(candA);
                store.SaveCandidate(candA);
                store.SaveCandidate(candB);

                BotCandidateSpec conflicting = MakeCandidate(
                    "verse-alpha", "cand_v2", "policy", "agro", shaOverride: "ffffffffffffffffffffffffffffffff");
                Action conflictSave = () => store.SaveCandidate(conflicting);
                conflictSave.Should().Throw<InvalidOperationException>();

                // Hypothesis append + duplicate refusal
                var hypA = new HypothesisRecord(
                    "verse-alpha", "hyp-1", "2026-12-23T00:00:00Z", "agent-a", "policy__agro",
                    "cand_v2", "inc_v1", "Push range", "EvalPromoted",
                    metrics: new Dictionary<string, double> { ["kd"] = 1.8 });
                store.AppendHypothesis(hypA);
                Action dupHyp = () => store.AppendHypothesis(hypA);
                dupHyp.Should().Throw<InvalidOperationException>();

                // Multi-verse isolation for same hypothesisId
                var hypB = new HypothesisRecord(
                    "verse-beta", "hyp-1", "2026-12-23T00:00:00Z", "agent-b", "policy__agro",
                    "cand_v2", "inc_v1", "Beta test", "DevMeasured");
                store.AppendHypothesis(hypB);

                // Atomic CAS promotion: rejected Eval keeps incumbent intact
                BenchmarkRunResult weakRun = MakeEvalRun(
                    "verse-alpha", "eval-weak", BenchmarkSuite.Eval, true,
                    "cand_v2", 10.1, 1205.0, 16, false, "inc_v1", 10.0, 1200.0,
                    MakeFixtures(20, "orbit", MatchEndReason.Completed));
                store.TryPromoteChampion(candA, weakRun, BenchmarkSuite.Eval, strictCpu: true, out PromotionVerdict weakVerdict)
                    .Should().BeFalse();
                weakVerdict.Promoted.Should().BeFalse();
                store.GetRoster("verse-alpha").Champions[candA.SlotKey].BotId.Should().Be("inc_v1");

                // Atomic CAS promotion: passing Eval replaces champion and preserves history
                BenchmarkRunResult strongRun = MakeEvalRun(
                    "verse-alpha", "eval-strong", BenchmarkSuite.Eval, true,
                    "cand_v2", 11.5, 1275.0, 16, false, "inc_v1", 10.0, 1200.0,
                    MakeFixtures(20, "orbit", MatchEndReason.Completed));
                store.SaveRun(strongRun);
                store.TryPromoteChampion(candA, strongRun, BenchmarkSuite.Eval, strictCpu: true, out PromotionVerdict strongVerdict, nowUtc: "2026-12-23T01:00:00Z")
                    .Should().BeTrue();
                strongVerdict.Promoted.Should().BeTrue();

                // Save replay + submission
                store.SaveReplay("verse-alpha", "eval-strong", 0, envelope);
                store.SaveSubmission(new BenchmarkSubmissionReport(
                    "sub-alpha-1", "verse-alpha", "cand_v2", "policy", "agro",
                    BenchmarkTrack.Iterative, SubmissionKind.PolicyDsl, candA.SourceSha256,
                    BenchmarkSuite.Eval, "2026-12-23T01:00:00Z",
                    1275.0, 35.0, 27.5, 5.33, 11.5, 1, 2, 70.0, 1.3, 0.04, 0.09, false, "OK"));
            }

            // Verify CultCache v4 directory store exists and forbidden legacy files do not
            File.Exists(Path.Combine(storeDir, "valhalla.cc")).Should().BeTrue();
            Directory.Exists(Path.Combine(storeDir, "valhalla.cc.records")).Should().BeTrue();
            File.Exists(Path.Combine(storeDir, ".league.lock")).Should().BeFalse();
            File.Exists(Path.Combine(storeDir, "champions.json")).Should().BeFalse();
            File.Exists(Path.Combine(storeDir, "hypotheses.ndjson")).Should().BeFalse();

            // Reopen in read-only mode and verify full persistence, multi-verse isolation, replay verify, and write refusal
            using (var ro = new CultCacheValhallaStore(storeDir, readOnly: true))
            {
                LeagueRosterState rosterA = ro.GetRoster("verse-alpha");
                rosterA.Champions["policy__agro"].BotId.Should().Be("cand_v2");
                rosterA.Champions["policy__agro"].History.Should().HaveCount(1);
                rosterA.Champions["policy__agro"].History[0].BotId.Should().Be("inc_v1");

                LeagueRosterState rosterB = ro.GetRoster("verse-beta");
                rosterB.Champions["policy__agro"].BotId.Should().Be("inc_v1");
                rosterB.Champions["policy__agro"].History.Should().BeEmpty();

                ro.ListCandidates("verse-alpha").Should().ContainSingle(c => c.BotId == "cand_v2");
                ro.GetCandidate("verse-beta", "cand_v2")!.SourceSha256.Should().Be("bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb");
                ro.ListHypotheses("verse-alpha").Should().ContainSingle(h => h.Hypothesis == "Push range");
                ro.ListHypotheses("verse-beta").Should().ContainSingle(h => h.Hypothesis == "Beta test");

                ro.ListRuns("verse-alpha").Should().ContainSingle(r => r.RunId == "eval-strong");
                BenchmarkRunResult? loadedRun = ro.GetRun("verse-alpha", "eval-strong");
                loadedRun.Should().NotBeNull();
                loadedRun!.Fixtures.Should().HaveCount(20);
                loadedRun.MatchTelemetryRows.Should().HaveCount(1);

                ro.ListReplayFixtures("verse-alpha", "eval-strong").Should().Equal(0);
                ValhallaReplayEnvelope? loadedReplay = ro.GetReplay("verse-alpha", "eval-strong", 0);
                loadedReplay.Should().NotBeNull();
                ValhallaReplayVerifier.Verify(envelope, loadedReplay!).Status.Should().Be(ReplayVerifyStatus.Match);

                ro.ListSubmissions("verse-alpha").Should().ContainSingle(s => s.SubmissionId == "sub-alpha-1");
                ro.GetSubmission("verse-alpha", "sub-alpha-1")!.Elo.Should().Be(1275.0);

                Action roSaveChamp = () => ro.SaveChampion(incA);
                roSaveChamp.Should().Throw<InvalidOperationException>();
                Action roSaveCand = () => ro.SaveCandidate(candA);
                roSaveCand.Should().Throw<InvalidOperationException>();
                Action roAppendHyp = () => ro.AppendHypothesis(new HypothesisRecord("verse-alpha", "h2", "t", "a", "s", "b", null, "h", "s"));
                roAppendHyp.Should().Throw<InvalidOperationException>();
                Action roSaveReplay = () => ro.SaveReplay("verse-alpha", "eval-strong", 1, envelope);
                roSaveReplay.Should().Throw<InvalidOperationException>();
            }
        }

        private static BotCandidateSpec MakeCandidate(
            string verseId,
            string botId,
            string arch,
            string strat,
            string shaOverride = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")
        {
            return new BotCandidateSpec(
                verseId: verseId,
                botId: botId,
                architectureId: arch,
                strategyId: strat,
                sourceKind: SubmissionKind.PolicyDsl,
                sourceSha256: shaOverride,
                sourcePayload: "rule main:\n  hold()\n");
        }

        private static ChampionSlot MakeChampion(
            string verseId,
            string botId,
            string arch,
            string strat,
            double cons,
            double elo)
        {
            return new ChampionSlot(
                verseId: verseId,
                slotKey: $"{arch}__{strat}",
                architectureId: arch,
                strategyId: strat,
                botId: botId,
                sourceKind: SubmissionKind.PolicyDsl,
                sourceSha256: "00000000000000000000000000000000",
                sourcePayload: "rule base:\n  hold()\n",
                promotedUtc: "2026-12-22T00:00:00Z",
                evalRunId: "seed",
                conservativeScore: cons,
                elo: elo,
                mu: cons + 25.0,
                sigma: 25.0 / 3.0);
        }

        private static IReadOnlyList<MatchFixtureResult> MakeFixtures(
            int count,
            string scenarioId,
            MatchEndReason endReason,
            int startIndex = 0)
        {
            var list = new List<MatchFixtureResult>(count);
            for (int i = 0; i < count; i++)
            {
                var fx = new MatchFixture(
                    fixtureIndex: startIndex + i,
                    scenarioId: scenarioId,
                    seed: 1000 + startIndex + i,
                    squadSize: 1,
                    variantTag: "",
                    slotBotIds: new[] { "cand_v2", "inc_v1" },
                    squadBotIds: new[] { "cand_v2", "inc_v1" });
                var slots = new[]
                {
                    new SlotMatchResult(0, "cand_v2", 1, false, false, null, 100, 10, 0.1, new Dictionary<string, double>()),
                    new SlotMatchResult(1, "inc_v1", 2, false, false, null, 100, 10, 0.1, new Dictionary<string, double>())
                };
                list.Add(new MatchFixtureResult(fx, endReason, 12.0, 360, 0x1234UL, null, slots, null));
            }
            return list;
        }

        private static BenchmarkRunResult MakeEvalRun(
            string verseId,
            string runId,
            BenchmarkSuite suite,
            bool strictCpu,
            string candId, double candCons, double candElo, int candMatches, bool candDq,
            string incId, double incCons, double incElo,
            IReadOnlyList<MatchFixtureResult> fixtures,
            IReadOnlyDictionary<string, double>? candMetrics = null,
            IReadOnlyDictionary<string, double>? incMetrics = null)
        {
            var meta = new BenchmarkRunMetadata(
                runId: runId,
                verseId: verseId,
                verseRev: 1,
                codeRev: "c1",
                catalogRev: "cat1",
                hostClass: "net10-test",
                suite: suite,
                mode: "Ffa",
                scenarioFilter: null,
                mirrors: 2,
                maxSimSeconds: 60.0,
                threads: 1,
                elapsedSec: 0.5,
                matchesPerSec: 40.0,
                cpuBudgetMs: 1.0,
                strictCpu: strictCpu,
                timestampUtc: "2026-12-23T00:30:00Z");

            var lb = new[]
            {
                new LeaderboardEntry(1, candId, "policy", "agro", candElo, 20.0, candCons + 15.0, 5.0, candCons, candMatches, candMatches, 65.0, 1.35, 0.04, 0.09, "1000", candDq ? "DQ_CPU" : "OK", candDq, candMetrics),
                new LeaderboardEntry(2, incId, "policy", "agro", incElo, 20.0, incCons + 15.0, 5.0, incCons, candMatches, candMatches, 35.0, 1.65, 0.05, 0.11, "1001", "OK", false, incMetrics)
            };

            var telemetry = new[]
            {
                new MatchSlotTelemetryRow(verseId, runId, 0, "orbit", 1000, 1, "", 0, candId, "policy", "agro", 1, candDq, false, 10, 0.04, 0.09, 25.0, 8.33, 25.8, 7.9)
            };

            return new BenchmarkRunResult(meta, lb, fixtures, Array.Empty<string>(), telemetry);
        }
    }
}
