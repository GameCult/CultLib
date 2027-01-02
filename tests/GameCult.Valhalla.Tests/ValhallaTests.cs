using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using FluentAssertions;
using NUnit.Framework;

namespace GameCult.Valhalla.Tests
{
    [TestFixture]
    public sealed class ValhallaTests
    {
        private static string Sha(string tag) => BotEntryMeta.ComputeBuiltInHash(tag);

        [Test]
        public void OpenSkillEngine_WengLinAlg4_Math_Ties_KappaClamp_ExtremeMu_Duplicates_AndPermutationInvariance()
        {
            var os = new OpenSkillEngine();
            os.UpdateMatch(new[]
            {
                new TeamPerformance(1, new[] { "alpha" }),
                new TeamPerformance(2, new[] { "beta" })
            });

            SkillRating a = os.GetRating("alpha");
            SkillRating b = os.GetRating("beta");
            a.Mu.Should().BeGreaterThan(25.0);
            b.Mu.Should().BeLessThan(25.0);
            (a.Mu + b.Mu).Should().BeApproximately(50.0, 1e-12);
            a.Sigma.Should().BeLessThan(25.0 / 3.0);
            b.Sigma.Should().BeApproximately(a.Sigma, 1e-12);
            a.MatchesPlayed.Should().Be(1);
            b.MatchesPlayed.Should().Be(1);

            os.UpdateMatch(new[] { new TeamPerformance(1, new[] { "solo_bot" }) });
            os.GetRating("solo_bot").MatchesPlayed.Should().Be(0);

            var tiedEngine = new OpenSkillEngine();
            tiedEngine.UpdateMatch(new[]
            {
                new TeamPerformance(1, new[] { "t1" }),
                new TeamPerformance(2, new[] { "t2a" }),
                new TeamPerformance(2, new[] { "t2b" }),
                new TeamPerformance(4, new[] { "t4" })
            });
            tiedEngine.GetRating("t2a").Mu.Should().BeApproximately(tiedEngine.GetRating("t2b").Mu, 1e-12);
            tiedEngine.GetRating("t2a").Sigma.Should().BeApproximately(tiedEngine.GetRating("t2b").Sigma, 1e-12);
            tiedEngine.GetRating("t1").Mu.Should().BeGreaterThan(tiedEngine.GetRating("t2a").Mu);
            tiedEngine.GetRating("t2a").Mu.Should().BeGreaterThan(tiedEngine.GetRating("t4").Mu);

            var extremeEngine = new OpenSkillEngine();
            extremeEngine.SetRating("giant", 10000.0, 1.0, 10);
            extremeEngine.SetRating("ant", -10000.0, 1.0, 10);
            extremeEngine.UpdateMatch(new[]
            {
                new TeamPerformance(1, new[] { "giant" }),
                new TeamPerformance(2, new[] { "ant" })
            });
            double.IsFinite(extremeEngine.GetRating("giant").Mu).Should().BeTrue();
            double.IsFinite(extremeEngine.GetRating("ant").Mu).Should().BeTrue();
            double.IsFinite(extremeEngine.GetRating("giant").Sigma).Should().BeTrue();

            var kappaEngine = new OpenSkillEngine(new OpenSkillConfig(kappa: 0.5, beta: 0.01));
            kappaEngine.SetRating("k1", 25.0, 10.0, 0);
            kappaEngine.SetRating("k2", 25.0, 10.0, 0);
            kappaEngine.UpdateMatch(new[]
            {
                new TeamPerformance(1, new[] { "k1" }),
                new TeamPerformance(2, new[] { "k2" })
            });
            kappaEngine.GetRating("k1").Sigma.Should().BeGreaterThanOrEqualTo(10.0 * Math.Sqrt(0.5) - 1e-9);

            var dupEngine = new OpenSkillEngine();
            dupEngine.UpdateMatch(new[]
            {
                new TeamPerformance(1, new[] { "clone" }),
                new TeamPerformance(2, new[] { "clone" })
            });
            dupEngine.GetRating("clone").MatchesPlayed.Should().Be(1);
            double.IsFinite(dupEngine.GetRating("clone").Mu).Should().BeTrue();

            var e1 = new OpenSkillEngine(new OpenSkillConfig(tau: 0.05));
            var e2 = new OpenSkillEngine(new OpenSkillConfig(tau: 0.05));

            e1.SetRating("b1", 28.0, 6.0, 3);
            e1.SetRating("b2", 22.0, 7.0, 2);
            e1.SetRating("b3", 25.0, 5.5, 4);
            e1.SetRating("b4", 24.0, 6.5, 1);

            e2.SetRating("b1", 28.0, 6.0, 3);
            e2.SetRating("b2", 22.0, 7.0, 2);
            e2.SetRating("b3", 25.0, 5.5, 4);
            e2.SetRating("b4", 24.0, 6.5, 1);

            e1.UpdateMatch(new[]
            {
                new TeamPerformance(1, new[] { "b1", "b2" }),
                new TeamPerformance(2, new[] { "b3", "b4" })
            });
            e2.UpdateMatch(new[]
            {
                new TeamPerformance(2, new[] { "b4", "b3" }),
                new TeamPerformance(1, new[] { "b2", "b1" })
            });

            foreach (string id in new[] { "b1", "b2", "b3", "b4" })
            {
                e1.GetRating(id).Should().Be(e2.GetRating(id));
            }

            // Elo, conservative mu/Elo with nullable anchorBotId defaulting to InitialMu
            os.SetRating("anchor_ref", 25.0, 4.0, 5);
            os.GetElo("anchor_ref").Should().BeApproximately(1200.0, 1e-9);
            os.GetElo("anchor_ref", "anchor_ref").Should().BeApproximately(1200.0, 1e-9);
            os.GetUncertainty95("anchor_ref").Should().BeApproximately(2.0 * 4.0 * 30.0, 1e-9);
            os.GetConservativeMu("anchor_ref").Should().BeApproximately(25.0 - 12.0, 1e-9);
            os.GetConservativeElo("anchor_ref").Should().BeApproximately(1200.0 - 12.0 * 30.0, 1e-9);

            Assert.Throws<ArgumentException>(() => new OpenSkillEngine(new OpenSkillConfig(initialSigma: 0.0)));
            Assert.Throws<ArgumentNullException>(() => os.UpdateMatch(null!));
            Assert.Throws<ArgumentException>(() => os.UpdateMatch(new[] { new TeamPerformance(1, Array.Empty<string>()) }));
            Assert.Throws<ArgumentException>(() => os.EnsureBot("  "));
            Assert.Throws<ArgumentOutOfRangeException>(() => os.SetRating("x", 25.0, 0.0));
        }

        [Test]
        public void VerseConfig_AndSuiteCatalog_ValidateInputs()
        {
            var hc = HostDeterminismClass.Parse("net10-win-x64");
            var roster = VerseRosterSpec.Symmetric(2);

            Assert.Throws<ArgumentException>(() => new VerseConfig("", 1, "duel", "c", "k", hc, roster, 1.0, 0.1));
            Assert.Throws<ArgumentOutOfRangeException>(() => new VerseConfig("v", -1, "duel", "c", "k", hc, roster, 1.0, 0.1));
            Assert.Throws<ArgumentException>(() => new VerseConfig("v", 1, " ", "c", "k", hc, roster, 1.0, 0.1));
            Assert.Throws<ArgumentNullException>(() => new VerseConfig("v", 1, "duel", "c", "k", null!, roster, 1.0, 0.1));
            Assert.Throws<ArgumentNullException>(() => new VerseConfig("v", 1, "duel", "c", "k", hc, null!, 1.0, 0.1));
            Assert.Throws<ArgumentOutOfRangeException>(() => new VerseConfig("v", 1, "duel", "c", "k", hc, roster, double.NaN, 0.1));
            Assert.Throws<ArgumentOutOfRangeException>(() => new VerseConfig("v", 1, "duel", "c", "k", hc, roster, 1.0, 0.0));
            Assert.Throws<ArgumentOutOfRangeException>(() => new VerseConfig("v", 1, "duel", "c", "k", hc, roster, 1.0, 0.1, cpuBudgetMs: -1.0));
            Assert.Throws<ArgumentOutOfRangeException>(() => VerseRosterSpec.Symmetric(0));
            Assert.Throws<ArgumentException>(() => new SideSpec("  ", 1));
            Assert.Throws<ArgumentOutOfRangeException>(() => new SideSpec("fighter", 0));

            Assert.Throws<ArgumentException>(() => new ScenarioSeedSpec("  ", 1));
            var catalog = new SuiteCatalog();
            catalog.HasSuite(BenchmarkSuite.Eval).Should().BeFalse();
            Assert.Throws<KeyNotFoundException>(() => catalog.GetSeeds(BenchmarkSuite.Eval));
            catalog.Register(BenchmarkSuite.Dev, new ScenarioSeedSpec("s1", 10, "v1"));
            catalog.HasSuite(BenchmarkSuite.Dev).Should().BeTrue();
            catalog.GetSeeds(BenchmarkSuite.Dev, "missing").Should().BeEmpty();
        }

        [Test]
        public void TournamentScheduler_CoversAllBranches_NoArrayAliasing_Fnv1aVectors_AndValidation()
        {
            var catalog = new SuiteCatalog();
            catalog.Register(BenchmarkSuite.Quick,
                new ScenarioSeedSpec("arena_alpha", 101, "std"),
                new ScenarioSeedSpec("arena_beta", 202, "drop"),
                new ScenarioSeedSpec("arena_alpha", 103, "std"),
                new ScenarioSeedSpec("arena_beta", 204, "drop"),
                new ScenarioSeedSpec("arena_alpha", 105, "std"),
                new ScenarioSeedSpec("arena_beta", 206, "drop"));

            IReadOnlyList<ScenarioSeedSpec> allSeeds = catalog.GetSeeds(BenchmarkSuite.Quick);
            string[] bots6 = { "bot0", "bot1", "bot2", "bot3", "bot4", "bot5" };

            IReadOnlyList<MatchFixture> ffa12 = TournamentScheduler.BuildSchedule(allSeeds, bots6, VerseRosterSpec.Symmetric(12), mirrors: 2);
            ffa12.Should().HaveCount(12);
            ffa12[0].Sides.Should().NotBeSameAs(ffa12[1].Sides);
            ffa12[0].SideBotIds.Should().NotBeSameAs(ffa12[1].SideBotIds);

            IReadOnlyList<MatchFixture> ffa4 = TournamentScheduler.BuildSchedule(allSeeds, bots6, VerseRosterSpec.Symmetric(4), mirrors: 2);
            ffa4.Should().HaveCount(12);
            ffa4.Should().OnlyContain(f => f.SideBotIds.Length == 4);

            TournamentScheduler.BuildSchedule(allSeeds, new[] { "solo" }, VerseRosterSpec.Symmetric(3, 2), mirrors: 2)
                .Should().HaveCount(12);
            TournamentScheduler.BuildSchedule(allSeeds, new[] { "a", "b" }, VerseRosterSpec.Symmetric(4, 3), mirrors: 4)
                .Should().HaveCount(24);
            TournamentScheduler.BuildSchedule(allSeeds, new[] { "a", "b", "c" }, VerseRosterSpec.Symmetric(4, 3), mirrors: 2)
                .Should().HaveCount(12);
            TournamentScheduler.BuildSchedule(allSeeds, new[] { "a", "b", "c", "d" }, VerseRosterSpec.Symmetric(4, 2), mirrors: 2)
                .Should().HaveCount(12);
            TournamentScheduler.BuildSchedule(allSeeds, bots6, VerseRosterSpec.Symmetric(1, 3), mirrors: 2)
                .Should().HaveCount(6);

            IReadOnlyList<MatchFixture> squads6 = TournamentScheduler.BuildSchedule(allSeeds, bots6, VerseRosterSpec.Symmetric(3, 2), mirrors: 3);
            squads6.Should().HaveCount(18);
            squads6.Should().OnlyContain(f => f.SideBotIds.Length == 3 && f.Sides.Length == 3 && f.Sides[0].UnitCount == 2);

            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (string b in bots6) counts[b] = 0;
            for (int i = 0; i < squads6.Count; i += 3)
            {
                foreach (string b in squads6[i].SideBotIds)
                {
                    counts[b]++;
                }
            }
            counts.Values.Should().OnlyContain(c => c == 3);

            TournamentScheduler.ComputeFnv1a(string.Empty).Should().Be(0x811C9DC5u);
            TournamentScheduler.ComputeFnv1a("a").Should().Be(0xE40C292Cu);
            TournamentScheduler.ComputeFnv1a("foobar").Should().Be(0xBF9CF968u);

            Assert.Throws<ArgumentException>(() =>
                TournamentScheduler.BuildSchedule(allSeeds, new[] { "", "  " }, VerseRosterSpec.Symmetric(2)));
            Assert.Throws<ArgumentException>(() =>
                TournamentScheduler.BuildSchedule(new[] { default(ScenarioSeedSpec) }, bots6, VerseRosterSpec.Symmetric(2)));
        }

        [Test]
        public void MatchRunner_CoversCompletion_Timeout_ZeroTick_HostFault_Advisory_AndAbortMatch()
        {
            var hc = HostDeterminismClass.Parse("net10-win-x64");
            var roster = VerseRosterSpec.Symmetric(2);
            var cfg = new VerseConfig("duel-v1", 1, "duelist", "abc123", "cat1", hc, roster, 1.0, 0.1, cpuBudgetMs: 5.0, cpuPolicy: CpuBudgetPolicy.AbortMatch);
            var fixture = new MatchFixture(0, "duel_arena", 42, "std", new[] { new SideSpec("contender", 1), new SideSpec("contender", 1) }, new[] { "fast_a", "fast_b" });
            var normalBrains = new Func<long, int, byte[]>[]
            {
                (tick, side) => new[] { (byte)(tick & 0xFF), (byte)side },
                (tick, side) => new[] { (byte)((tick * 2) & 0xFF), (byte)side }
            };

            var zeroHost = new DeterministicTestHost(cfg, completeAtTick: 0);
            MatchFixtureResult zeroRes = ValhallaMatchRunner.Run(zeroHost, fixture, normalBrains, captureReplay: true);
            zeroRes.EndReason.Should().Be(MatchEndReason.Completed);
            zeroRes.TickCount.Should().Be(0);
            zeroRes.Replay!.DigestFrames.Should().BeEmpty();

            var timeoutHost = new DeterministicTestHost(cfg, completeAtTick: 999);
            MatchFixtureResult timeoutRes = ValhallaMatchRunner.Run(timeoutHost, fixture, normalBrains);
            timeoutRes.EndReason.Should().Be(MatchEndReason.Timeout);
            timeoutRes.TickCount.Should().Be(10);

            var faultBrains = new Func<long, int, byte[]>[]
            {
                (tick, side) => new[] { (byte)tick },
                (tick, side) => tick == 2 ? throw new InvalidOperationException("brain exploded") : new[] { (byte)tick }
            };
            MatchFixtureResult faultRes = ValhallaMatchRunner.Run(new DeterministicTestHost(cfg, completeAtTick: 5), fixture, faultBrains);
            faultRes.EndReason.Should().Be(MatchEndReason.Faulted);
            faultRes.FaultMessage.Should().Contain("brain exploded");
            faultRes.SideResults[0].Faulted.Should().BeFalse();
            faultRes.SideResults[1].Faulted.Should().BeTrue();

            var hostFault = new DeterministicTestHost(cfg, completeAtTick: 5, throwHostFaultAtTick: 2);
            MatchFixtureResult hostFaultRes = ValhallaMatchRunner.Run(hostFault, fixture, normalBrains);
            hostFaultRes.EndReason.Should().Be(MatchEndReason.Faulted);
            hostFaultRes.FaultMessage.Should().Contain("host physics boom");
            hostFaultRes.SideResults[0].Faulted.Should().BeFalse();
            hostFaultRes.SideResults[1].Faulted.Should().BeFalse();

            var slowBrains = new Func<long, int, byte[]>[]
            {
                (tick, side) => new[] { (byte)tick },
                (tick, side) =>
                {
                    Thread.Sleep(15);
                    return new[] { (byte)tick };
                }
            };

            var advisoryCfg = new VerseConfig("duel-v1", 1, "duelist", "abc123", "cat1", hc, roster, 1.0, 0.1, cpuBudgetMs: 1.0, cpuPolicy: CpuBudgetPolicy.Advisory);
            MatchFixtureResult advisoryRes = ValhallaMatchRunner.Run(new DeterministicTestHost(advisoryCfg, completeAtTick: 2), fixture, slowBrains);
            advisoryRes.EndReason.Should().Be(MatchEndReason.Completed);
            advisoryRes.SideResults[1].Disqualified.Should().BeFalse();

            var zeroBudgetCfg = new VerseConfig("duel-v1", 1, "duelist", "abc123", "cat1", hc, roster, 1.0, 0.1, cpuBudgetMs: 0.0, cpuPolicy: CpuBudgetPolicy.AbortMatch);
            MatchFixtureResult zeroBudgetRes = ValhallaMatchRunner.Run(new DeterministicTestHost(zeroBudgetCfg, completeAtTick: 2), fixture, slowBrains);
            zeroBudgetRes.EndReason.Should().Be(MatchEndReason.Completed);
            zeroBudgetRes.SideResults[1].Disqualified.Should().BeFalse();

            var abortCfg = new VerseConfig("duel-v1", 1, "duelist", "abc123", "cat1", hc, roster, 1.0, 0.1, cpuBudgetMs: 1.0, cpuPolicy: CpuBudgetPolicy.AbortMatch);
            MatchFixtureResult dqRes = ValhallaMatchRunner.Run(new DeterministicTestHost(abortCfg, completeAtTick: 5), fixture, slowBrains);
            dqRes.EndReason.Should().Be(MatchEndReason.Disqualified);
            dqRes.SideResults[0].Disqualified.Should().BeFalse();
            dqRes.SideResults[1].Disqualified.Should().BeTrue();
            dqRes.SideResults[1].MaxDecisionMs.Should().BeGreaterThan(1.0);
        }

        [Test]
        public void ReplayEnvelope_AndVerifier_RejectOomBombs_Corruption_Mutations_MetadataMismatches_AndCommandDivergence()
        {
            var hc = HostDeterminismClass.Parse("net10-win-x64");
            var roster = VerseRosterSpec.Symmetric(2);
            var cfg = new VerseConfig("duel-v1", 1, "duelist", "abc123", "cat1", hc, roster, 1.0, 0.1);
            var fixture = new MatchFixture(0, "duel_arena", 42, "std", new[] { new SideSpec("contender", 1), new SideSpec("contender", 1) }, new[] { "fast_a", "fast_b" });
            var normalBrains = new Func<long, int, byte[]>[]
            {
                (tick, side) => new[] { (byte)(tick & 0xFF), (byte)side },
                (tick, side) => new[] { (byte)((tick * 2) & 0xFF), (byte)side }
            };

            string hashA = Sha("fast_a");
            string hashB = Sha("fast_b");
            var host = new DeterministicTestHost(cfg, completeAtTick: 5);
            MatchFixtureResult completed = ValhallaMatchRunner.Run(
                host,
                fixture,
                normalBrains,
                captureReplay: true,
                submissionHashes: new[] { hashA, hashB });

            ValhallaReplayEnvelope env = completed.Replay!;
            byte[] validBytes = env.ToBytes();
            ValhallaReplayEnvelope decoded = ValhallaReplayEnvelope.Read(validBytes);

            byte[] copyPayload = decoded.CommandFrames[0].Payload;
            byte origByte = copyPayload[0];
            copyPayload[0] = (byte)(origByte ^ 0xFF);
            decoded.CommandFrames[0].Payload[0].Should().Be(origByte);

            byte[] srcBytes = { 1, 2, 3 };
            var recordedCmd = new RecordedSideCommand(0, srcBytes);
            srcBytes[0] = 99;
            recordedCmd.Payload[0].Should().Be(1);
            byte[] drainedCopy = recordedCmd.Payload;
            drainedCopy[0] = 77;
            recordedCmd.Payload[0].Should().Be(1);

            ReplayVerifyResult matchRes = ValhallaReplayVerifier.Verify(decoded, host, fixture, normalBrains, new[] { hashA, hashB });
            matchRes.Status.Should().Be(ReplayVerifyStatus.Match);
            matchRes.IsMatch.Should().BeTrue();

            static byte[] BuildRawV2Header(int sideCount, int subCount, int cmdCount, int digCount, int evtCount)
            {
                using var ms = new MemoryStream();
                using var bw = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true);
                bw.Write(ValhallaReplayEnvelope.BinaryMagic);
                bw.Write(ValhallaReplayEnvelope.FormatVersion);
                bw.Write("v");
                bw.Write(1);
                bw.Write("duelist");
                bw.Write("c");
                bw.Write("k");
                bw.Write(Sha("ont"));
                bw.Write("s");
                bw.Write(42);
                bw.Write("std");
                bw.Write("net10-win-x64");
                bw.Write((int)MatchEndReason.Completed);
                bw.Write(1.0);
                bw.Write(0.5);
                bw.Write(5L);
                bw.Write(0.1);
                bw.Write(0.0);
                bw.Write((int)CpuBudgetPolicy.Advisory);
                bw.Write(sideCount);
                if (sideCount == 1)
                {
                    bw.Write("contender");
                    bw.Write(1);
                    bw.Write("b0");
                    bw.Write(subCount);
                    if (subCount == 0)
                    {
                        bw.Write(cmdCount);
                        if (cmdCount == 0)
                        {
                            bw.Write(digCount);
                            if (digCount == 0)
                            {
                                bw.Write(evtCount);
                            }
                        }
                    }
                }
                return ms.ToArray();
            }

            foreach (byte[] bomb in new[]
            {
                BuildRawV2Header(0x10000000, 0, 0, 0, 0),
                BuildRawV2Header(1, 0x10000000, 0, 0, 0),
                BuildRawV2Header(1, 0, 0x20000000, 0, 0),
                BuildRawV2Header(1, 0, 0, 0x20000000, 0),
                BuildRawV2Header(1, 0, 0, 0, 0x20000000)
            })
            {
                long allocBefore = GC.GetAllocatedBytesForCurrentThread();
                Assert.Throws<InvalidDataException>(() => ValhallaReplayEnvelope.Read(bomb));
                (GC.GetAllocatedBytesForCurrentThread() - allocBefore).Should().BeLessThan(1024 * 1024);
            }

            byte[] sideCountExceed = BuildRawV2Header(500, 0, 0, 0, 0);
            long beforeSideSmall = GC.GetAllocatedBytesForCurrentThread();
            Assert.Throws<EndOfStreamException>(() => ValhallaReplayEnvelope.Read(sideCountExceed));
            (GC.GetAllocatedBytesForCurrentThread() - beforeSideSmall).Should().BeLessThan(256 * 1024);

            using (var nonSeek = new NonSeekableStream(BuildRawV2Header(1, 0, 100000, 0, 0)))
            {
                long beforeNs = GC.GetAllocatedBytesForCurrentThread();
                Assert.Throws<EndOfStreamException>(() => ValhallaReplayEnvelope.Read(nonSeek));
                (GC.GetAllocatedBytesForCurrentThread() - beforeNs).Should().BeLessThan(256 * 1024);
            }

            byte[] withTrailing = new byte[validBytes.Length + 4];
            Buffer.BlockCopy(validBytes, 0, withTrailing, 0, validBytes.Length);
            Assert.Throws<InvalidDataException>(() => ValhallaReplayEnvelope.Read(withTrailing));

            byte[] badMagic = (byte[])validBytes.Clone();
            badMagic[0] ^= 0xFF;
            Assert.Throws<InvalidDataException>(() => ValhallaReplayEnvelope.Read(badMagic));

            byte[] v1Version = (byte[])validBytes.Clone();
            v1Version[4] = 1;
            Assert.Throws<InvalidDataException>(() => ValhallaReplayEnvelope.Read(v1Version));

            byte[] truncated = new byte[validBytes.Length / 2];
            Buffer.BlockCopy(validBytes, 0, truncated, 0, truncated.Length);
            Assert.Throws<EndOfStreamException>(() => ValhallaReplayEnvelope.Read(truncated));

            Assert.Throws<ArgumentOutOfRangeException>(() => new ReplayCommandFrame(1, -1, Array.Empty<byte>()));
            Assert.Throws<ArgumentOutOfRangeException>(() => new ValhallaReplayEnvelope(
                "v", 1, "duelist", "c", "k", "", "s", 1, "", roster, new[] { "a", "b" },
                MatchEndReason.Completed, 1.0, 0.5, 5, double.NaN, 0.0, CpuBudgetPolicy.Advisory,
                hc, Array.Empty<string>(), Array.Empty<ReplayCommandFrame>(), Array.Empty<ReplayDigestFrame>(), Array.Empty<ReplaySystemEvent>(), 0UL));

            ValhallaReplayEnvelope CloneWith(
                string? verseId = null, int? verseRev = null, string? leagueId = null, string? codeRev = null,
                string? catalogRev = null, string? scenarioId = null, int? seed = null, HostDeterminismClass? hostClass = null,
                double? fixedDt = null, IReadOnlyList<string>? subs = null, IReadOnlyList<ReplayCommandFrame>? cmds = null,
                IReadOnlyList<ReplayDigestFrame>? digs = null, ulong? finalDigest = null)
                => new ValhallaReplayEnvelope(
                    verseId ?? env.VerseId,
                    verseRev ?? env.VerseRev,
                    leagueId ?? env.LeagueId,
                    codeRev ?? env.CodeRev,
                    catalogRev ?? env.CatalogRev,
                    env.OntologyDigest,
                    scenarioId ?? env.ScenarioId,
                    seed ?? env.Seed,
                    env.VariantTag,
                    env.Roster,
                    env.SideBotIds,
                    env.EndReason,
                    env.MaxSimSeconds,
                    env.SimTime,
                    env.TickCount,
                    fixedDt ?? env.FixedDt,
                    env.CpuBudgetMs,
                    env.CpuPolicy,
                    hostClass ?? env.HostClass,
                    subs ?? env.SubmissionHashes,
                    cmds ?? env.CommandFrames,
                    digs ?? env.DigestFrames,
                    env.SystemEvents,
                    finalDigest ?? env.FinalDigest);

            ValhallaReplayVerifier.Verify(env, CloneWith(hostClass: HostDeterminismClass.Parse("net10-linux-x64"))).Status.Should().Be(ReplayVerifyStatus.HostClassMismatch);
            ValhallaReplayVerifier.Verify(env, CloneWith(verseId: "other")).Status.Should().Be(ReplayVerifyStatus.MetadataMismatch);
            ValhallaReplayVerifier.Verify(env, CloneWith(verseRev: 99)).Status.Should().Be(ReplayVerifyStatus.MetadataMismatch);
            ValhallaReplayVerifier.Verify(env, CloneWith(leagueId: "other")).Status.Should().Be(ReplayVerifyStatus.MetadataMismatch);
            ValhallaReplayVerifier.Verify(env, CloneWith(codeRev: "other")).Status.Should().Be(ReplayVerifyStatus.MetadataMismatch);
            ValhallaReplayVerifier.Verify(env, CloneWith(catalogRev: "other")).Status.Should().Be(ReplayVerifyStatus.MetadataMismatch);
            ValhallaReplayVerifier.Verify(env, CloneWith(scenarioId: "other")).Status.Should().Be(ReplayVerifyStatus.MetadataMismatch);
            ValhallaReplayVerifier.Verify(env, CloneWith(seed: 999)).Status.Should().Be(ReplayVerifyStatus.MetadataMismatch);
            ValhallaReplayVerifier.Verify(env, CloneWith(fixedDt: 0.05)).Status.Should().Be(ReplayVerifyStatus.MetadataMismatch);
            ValhallaReplayVerifier.Verify(env, CloneWith(subs: new[] { hashA, Sha("tampered") })).Status.Should().Be(ReplayVerifyStatus.MetadataMismatch);

            var mutatedCmds = new List<ReplayCommandFrame>(env.CommandFrames);
            mutatedCmds[2] = new ReplayCommandFrame(mutatedCmds[2].Tick, mutatedCmds[2].SideId, new byte[] { 0xFF });
            ReplayVerifyResult cmdDiv = ValhallaReplayVerifier.Verify(env, CloneWith(cmds: mutatedCmds));
            cmdDiv.Status.Should().Be(ReplayVerifyStatus.Diverged);
            cmdDiv.FirstDivergentTick.Should().Be(mutatedCmds[2].Tick);

            var shorterDigs = new List<ReplayDigestFrame>(env.DigestFrames);
            shorterDigs.RemoveAt(shorterDigs.Count - 1);
            ValhallaReplayVerifier.Verify(env, CloneWith(digs: shorterDigs)).Status.Should().Be(ReplayVerifyStatus.Diverged);
            ValhallaReplayVerifier.Verify(env, CloneWith(finalDigest: env.FinalDigest ^ 1UL)).Status.Should().Be(ReplayVerifyStatus.Diverged);

            var diffVerseHost = new DeterministicTestHost(new VerseConfig("other-v", 1, "duelist", "abc123", "cat1", hc, roster, 1.0, 0.1), 5);
            ValhallaReplayVerifier.Verify(env, diffVerseHost, fixture, normalBrains).Status.Should().Be(ReplayVerifyStatus.MetadataMismatch);
            diffVerseHost.TickCount.Should().Be(0);

            var diffSeedFixture = new MatchFixture(0, "duel_arena", 777, "std", fixture.Sides, fixture.SideBotIds);
            var cleanHost = new DeterministicTestHost(cfg, 5);
            ValhallaReplayVerifier.Verify(env, cleanHost, diffSeedFixture, normalBrains).Status.Should().Be(ReplayVerifyStatus.MetadataMismatch);
            cleanHost.TickCount.Should().Be(0);

            ValhallaReplayVerifier.Verify(env, cleanHost, fixture, normalBrains, new[] { hashA, Sha("wrong") })
                .Status.Should().Be(ReplayVerifyStatus.MetadataMismatch);

            var divergentHost = new DeterministicTestHost(cfg, completeAtTick: 5, divergeAtTick: 3);
            ReplayVerifyResult divRes = ValhallaReplayVerifier.Verify(decoded, divergentHost, fixture, normalBrains);
            divRes.Status.Should().Be(ReplayVerifyStatus.Diverged);
            divRes.FirstDivergentTick.Should().Be(3);
            divRes.ExpectedDigest.Should().Be(decoded.DigestFrames[2].Digest);
            divRes.ActualDigest.Should().NotBe(divRes.ExpectedDigest);

            // Non-canonical uppercase HostClass and invalid UTF-8 bytes rejected in VHLR v2 Read
            byte[] upperHostBytes;
            using (var ms = new MemoryStream())
            using (var bw = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true))
            {
                bw.Write(ValhallaReplayEnvelope.BinaryMagic);
                bw.Write(ValhallaReplayEnvelope.FormatVersion);
                bw.Write("v");
                bw.Write(1);
                bw.Write("duelist");
                bw.Write("c");
                bw.Write("k");
                bw.Write(Sha("ont"));
                bw.Write("s");
                bw.Write(42);
                bw.Write("std");
                bw.Write("NET10-WIN-X64");
                bw.Write((int)MatchEndReason.Completed);
                bw.Write(1.0);
                bw.Write(0.5);
                bw.Write(0L);
                bw.Write(0.1);
                bw.Write(0.0);
                bw.Write((int)CpuBudgetPolicy.Advisory);
                bw.Write(1);
                bw.Write("contender");
                bw.Write(1);
                bw.Write("b0");
                bw.Write(0);
                bw.Write(0);
                bw.Write(0);
                bw.Write(0);
                bw.Write(0UL);
                bw.Flush();
                upperHostBytes = ms.ToArray();
            }
            Assert.Throws<InvalidDataException>(() => ValhallaReplayEnvelope.Read(upperHostBytes));

            byte[] invalidUtf8Bytes;
            using (var ms = new MemoryStream())
            using (var bw = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true))
            {
                bw.Write(ValhallaReplayEnvelope.BinaryMagic);
                bw.Write(ValhallaReplayEnvelope.FormatVersion);
                bw.Write((byte)2);
                bw.Write((byte)0xFF);
                bw.Write((byte)0xFE);
                bw.Flush();
                invalidUtf8Bytes = ms.ToArray();
            }
            Assert.Throws<InvalidDataException>(() => ValhallaReplayEnvelope.Read(invalidUtf8Bytes));

            // Verifier rejects role-swapped fixture.Sides against host.Config.Roster without running host
            var asymRoster = VerseRosterSpec.Asymmetric(new SideSpec("convoy", 1), new SideSpec("raider", 1));
            var asymCfg = new VerseConfig("escort-v1", 1, "escort", "abc123", "cat1", hc, asymRoster, 1.0, 0.1);
            var asymGoodFixture = new MatchFixture(0, "escort_s", 42, "std", new[] { new SideSpec("convoy", 1), new SideSpec("raider", 1) }, new[] { "fast_a", "fast_b" });
            var asymSwappedFixture = new MatchFixture(0, "escort_s", 42, "std", new[] { new SideSpec("raider", 1), new SideSpec("convoy", 1) }, new[] { "fast_a", "fast_b" });
            ValhallaReplayEnvelope asymEnv = ValhallaMatchRunner.Run(new DeterministicTestHost(asymCfg, completeAtTick: 3), asymGoodFixture, normalBrains, captureReplay: true).Replay!;
            var asymVerifyHost = new DeterministicTestHost(asymCfg, completeAtTick: 3);
            ValhallaReplayVerifier.Verify(asymEnv, asymVerifyHost, asymSwappedFixture, normalBrains).Status.Should().Be(ReplayVerifyStatus.MetadataMismatch);
            asymVerifyHost.TickCount.Should().Be(0);

            // R5 High Friction: Seekable stream > MaxEnvelopeBytes rejected, invalid OntologyDigest rejected, empty SubmissionHashes rejected in Verify
            using (var seekableOversize = new SeekableOversizeStream(ValhallaReplayEnvelope.MaxEnvelopeBytes + 1))
            {
                Assert.Throws<InvalidDataException>(() => ValhallaReplayEnvelope.Read(seekableOversize));
            }
            Assert.Throws<ArgumentException>(() => new ValhallaReplayEnvelope(
                "v", 1, "duelist", "c", "k", "bad-hex", "s", 1, "", roster, new[] { "a", "b" },
                MatchEndReason.Completed, 1.0, 0.5, 5, 0.1, 0.0, CpuBudgetPolicy.Advisory,
                hc, Array.Empty<string>(), Array.Empty<ReplayCommandFrame>(), Array.Empty<ReplayDigestFrame>(), Array.Empty<ReplaySystemEvent>(), 0UL));
            byte[] badOntBytes;
            using (var ms = new MemoryStream())
            using (var bw = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true))
            {
                bw.Write(ValhallaReplayEnvelope.BinaryMagic);
                bw.Write(ValhallaReplayEnvelope.FormatVersion);
                bw.Write("v");
                bw.Write(1);
                bw.Write("duelist");
                bw.Write("c");
                bw.Write("k");
                bw.Write("bad-hex");
                bw.Write("s");
                bw.Write(42);
                bw.Write("std");
                bw.Write("net10-win-x64");
                bw.Write((int)MatchEndReason.Completed);
                bw.Write(1.0);
                bw.Write(0.5);
                bw.Write(0L);
                bw.Write(0.1);
                bw.Write(0.0);
                bw.Write((int)CpuBudgetPolicy.Advisory);
                bw.Write(1);
                bw.Write("contender");
                bw.Write(1);
                bw.Write("b0");
                bw.Write(0);
                bw.Write(0);
                bw.Write(0);
                bw.Write(0);
                bw.Write(0UL);
                bw.Write(0);
                bw.Write(1);
                bw.Flush();
                badOntBytes = ms.ToArray();
            }
            Assert.Throws<InvalidDataException>(() => ValhallaReplayEnvelope.Read(badOntBytes));

            ValhallaReplayEnvelope noHashEnv = CloneWith(subs: Array.Empty<string>());
            ValhallaReplayVerifier.Verify(noHashEnv, noHashEnv).Status.Should().Be(ReplayVerifyStatus.MetadataMismatch);
            var cleanVerifyHost = new DeterministicTestHost(cfg, completeAtTick: 5);
            ValhallaReplayVerifier.Verify(noHashEnv, cleanVerifyHost, fixture, normalBrains).Status.Should().Be(ReplayVerifyStatus.MetadataMismatch);
            cleanVerifyHost.TickCount.Should().Be(0);

            // R5 Polish #5: Verify<TBrain> returns ReplayUnavailable (not NullReferenceException/ArgumentNullException) when rerun.Replay is null
            var nullReplayHost = new DeterministicTestHost(cfg, completeAtTick: 2, emitBadSideCommand: true);
            ReplayVerifyResult unavailRes = ValhallaReplayVerifier.Verify(env, nullReplayHost, fixture, normalBrains, new[] { hashA, hashB });
            unavailRes.IsMatch.Should().BeFalse();
            unavailRes.Status.Should().Be(ReplayVerifyStatus.ReplayUnavailable);
            unavailRes.MismatchReason.Should().Contain("replay");

            // R6: Write/ToBytes enforces MaxEnvelopeBytes symmetry & Read rejects UnitCount sum overflow with InvalidDataException
            var hugePayload = new byte[ValhallaReplayEnvelope.MaxPayloadBytes];
            var hugeCmds = new[]
            {
                new ReplayCommandFrame(1, 0, hugePayload),
                new ReplayCommandFrame(2, 0, hugePayload),
                new ReplayCommandFrame(3, 0, hugePayload),
                new ReplayCommandFrame(4, 0, hugePayload),
                new ReplayCommandFrame(5, 0, hugePayload)
            };
            var oversizeEnv = new ValhallaReplayEnvelope(
                "v", 1, "duelist", "c", "k", Sha("ont"), "s", 1, "", roster, new[] { "a", "b" },
                MatchEndReason.Completed, 1.0, 0.5, 5, 0.1, 0.0, CpuBudgetPolicy.Advisory,
                hc, new[] { hashA, hashB }, hugeCmds, Array.Empty<ReplayDigestFrame>(), Array.Empty<ReplaySystemEvent>(), 0UL);
            Assert.Throws<InvalidOperationException>(() => oversizeEnv.ToBytes());
            using (var sink = new MemoryStream())
            {
                Assert.Throws<InvalidOperationException>(() => oversizeEnv.Write(sink));
                sink.Length.Should().Be(0);
            }

            byte[] unitOverflowBytes;
            using (var ms = new MemoryStream())
            using (var bw = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true))
            {
                bw.Write(ValhallaReplayEnvelope.BinaryMagic);
                bw.Write(ValhallaReplayEnvelope.FormatVersion);
                bw.Write("v");
                bw.Write(1);
                bw.Write("duelist");
                bw.Write("c");
                bw.Write("k");
                bw.Write(Sha("ont"));
                bw.Write("s");
                bw.Write(42);
                bw.Write("std");
                bw.Write("net10-win-x64");
                bw.Write((int)MatchEndReason.Completed);
                bw.Write(1.0);
                bw.Write(0.5);
                bw.Write(0L);
                bw.Write(0.1);
                bw.Write(0.0);
                bw.Write((int)CpuBudgetPolicy.Advisory);
                bw.Write(2);
                bw.Write("side_a");
                bw.Write(int.MaxValue);
                bw.Write("side_b");
                bw.Write(1);
                bw.Write("b0");
                bw.Write("b1");
                bw.Write(0);
                bw.Write(0);
                bw.Write(0);
                bw.Write(0);
                bw.Write(0UL);
                bw.Write(0);
                bw.Write(1);
                bw.Flush();
                unitOverflowBytes = ms.ToArray();
            }
            Assert.Throws<InvalidDataException>(() => ValhallaReplayEnvelope.Read(unitOverflowBytes));
        }

        private sealed class SeekableOversizeStream : Stream
        {
            private readonly long _length;
            private long _pos;
            public SeekableOversizeStream(long length) => _length = length;
            public override bool CanRead => true;
            public override bool CanSeek => true;
            public override bool CanWrite => false;
            public override long Length => _length;
            public override long Position { get => _pos; set => _pos = value; }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => 0;
            public override long Seek(long offset, SeekOrigin origin) => _pos = offset;
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        private sealed class NonSeekableStream : Stream
        {
            private readonly MemoryStream _inner;
            public NonSeekableStream(byte[] data) => _inner = new MemoryStream(data, writable: false);
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() => _inner.Flush();
            public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            protected override void Dispose(bool disposing)
            {
                if (disposing) _inner.Dispose();
                base.Dispose(disposing);
            }
        }

        private sealed class DeterministicTestHost : IVerseHost<Func<long, int, byte[]>>
        {
            private readonly int _completeAtTick;
            private readonly int _divergeAtTick;
            private readonly int _throwHostFaultAtTick;
            private readonly bool _emitBadSideCommand;
            private IReadOnlyList<Func<long, int, byte[]>> _brains = Array.Empty<Func<long, int, byte[]>>();
            private readonly List<RecordedSideCommand> _cmds = new List<RecordedSideCommand>();
            private readonly List<RecordedSystemEvent> _events = new List<RecordedSystemEvent>();
            private ulong _digest;
            private long _tick;
            private double _simTime;

            public DeterministicTestHost(VerseConfig config, int completeAtTick, int divergeAtTick = -1, int throwHostFaultAtTick = -1, bool emitBadSideCommand = false)
            {
                Config = config;
                _completeAtTick = completeAtTick;
                _divergeAtTick = divergeAtTick;
                _throwHostFaultAtTick = throwHostFaultAtTick;
                _emitBadSideCommand = emitBadSideCommand;
            }

            public VerseConfig Config { get; }
            public bool IsCompleted => _tick >= _completeAtTick;
            public double SimTime => _simTime;
            public long TickCount => _tick;

            public void InitializeForFixture(MatchFixture fixture, IReadOnlyList<Func<long, int, byte[]>> sideBrains)
            {
                _brains = sideBrains;
                _tick = 0;
                _simTime = 0.0;
                _digest = (ulong)(uint)fixture.Seed ^ 0x9E3779B97F4A7C15UL;
                _cmds.Clear();
                _events.Clear();
            }

            public void Step(double fixedDt, SlotDecisionMeter? decisionMeter = null)
            {
                _tick++;
                _simTime += fixedDt;
                _cmds.Clear();
                _events.Clear();

                for (int side = 0; side < _brains.Count; side++)
                {
                    int capturedSide = side;
                    byte[] payload = decisionMeter != null
                        ? decisionMeter.Measure(side, () => _brains[capturedSide](_tick, capturedSide))
                        : _brains[side](_tick, side);

                    _cmds.Add(new RecordedSideCommand(side, payload));
                    unchecked
                    {
                        for (int i = 0; i < payload.Length; i++)
                        {
                            _digest = (_digest * 1099511628211UL) ^ payload[i];
                        }
                    }
                }

                if (_tick == _throwHostFaultAtTick)
                {
                    throw new InvalidOperationException("host physics boom");
                }

                if (_tick == _divergeAtTick)
                {
                    _digest ^= 0xDEADBEEFUL;
                }
            }

            public void OnSideForfeited(int sideId)
            {
                _events.Add(new RecordedSystemEvent(_tick, RecordedSystemEventKind.SideForfeited, new[] { (byte)sideId }));
            }

            public IReadOnlyList<int> GetPlacements() => new[] { 1, 2 };
            public ulong ComputeStateDigest() => _digest;
            public IReadOnlyDictionary<string, double> ReadMetrics(int sideId)
                => new Dictionary<string, double> { { "score", _tick + sideId } };
            public IReadOnlyList<RecordedSideCommand> DrainRecordedCommands()
                => _emitBadSideCommand && _tick >= 1
                    ? new[] { new RecordedSideCommand(99, new byte[] { 1 }) }
                    : _cmds.ToArray();
            public IReadOnlyList<RecordedSystemEvent> DrainSystemEvents() => _events.ToArray();
        }
    }
}
