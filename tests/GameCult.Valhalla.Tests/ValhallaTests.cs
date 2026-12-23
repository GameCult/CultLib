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
        [Test]
        public void OpenSkillEngine_WengLinAlg4_Math_Ties_KappaClamp_ExtremeMu_Duplicates_AndPermutationInvariance()
        {
            // 2-player match: winner gains mu, loser loses mu symmetrically from equal prior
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

            // Single-team match is a no-op on mu/sigma but ensures bot
            os.UpdateMatch(new[] { new TeamPerformance(1, new[] { "solo_bot" }) });
            os.GetRating("solo_bot").MatchesPlayed.Should().Be(0);

            // 4-team match with tie at rank 2 -> tied teams get identical updates from identical priors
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

            // Extreme Mu differences remain finite via log-sum-exp stabilization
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

            // Kappa clamp prevents sigma collapsing to 0
            var kappaEngine = new OpenSkillEngine(new OpenSkillConfig(kappa: 0.5, beta: 0.01));
            kappaEngine.SetRating("k1", 25.0, 10.0, 0);
            kappaEngine.SetRating("k2", 25.0, 10.0, 0);
            kappaEngine.UpdateMatch(new[]
            {
                new TeamPerformance(1, new[] { "k1" }),
                new TeamPerformance(2, new[] { "k2" })
            });
            kappaEngine.GetRating("k1").Sigma.Should().BeGreaterThanOrEqualTo(10.0 * Math.Sqrt(0.5) - 1e-9);

            // Duplicate bot across multiple slots accumulates updates cleanly
            var dupEngine = new OpenSkillEngine();
            dupEngine.UpdateMatch(new[]
            {
                new TeamPerformance(1, new[] { "clone" }),
                new TeamPerformance(2, new[] { "clone" })
            });
            dupEngine.GetRating("clone").MatchesPlayed.Should().Be(1);
            double.IsFinite(dupEngine.GetRating("clone").Mu).Should().BeTrue();

            // Permutation invariance across team order AND intra-team member order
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

            // Elo, conservative mu/Elo, and uncertainty helpers
            os.SetRating("v0_baseline", 25.0, 4.0, 5);
            os.GetElo("v0_baseline").Should().BeApproximately(1200.0, 1e-9);
            os.GetUncertainty95("v0_baseline").Should().BeApproximately(2.0 * 4.0 * 30.0, 1e-9);
            os.GetConservativeMu("v0_baseline").Should().BeApproximately(25.0 - 12.0, 1e-9);
            os.GetConservativeElo("v0_baseline").Should().BeApproximately(1200.0 - 12.0 * 30.0, 1e-9);

            // Validation guards
            Assert.Throws<ArgumentException>(() => new OpenSkillEngine(new OpenSkillConfig(initialSigma: 0.0)));
            Assert.Throws<ArgumentNullException>(() => os.UpdateMatch(null!));
            Assert.Throws<ArgumentException>(() => os.UpdateMatch(new[] { new TeamPerformance(1, Array.Empty<string>()) }));
            Assert.Throws<ArgumentException>(() => os.EnsureBot("  "));
            Assert.Throws<ArgumentOutOfRangeException>(() => os.SetRating("x", 25.0, 0.0));
        }

        [Test]
        public void VerseConfig_AndSuiteCatalog_ValidateInputs()
        {
            Assert.Throws<ArgumentException>(() => new VerseConfig("", 1, "c", "k", "h", 2, 1, 1.0, 0.1));
            Assert.Throws<ArgumentOutOfRangeException>(() => new VerseConfig("v", -1, "c", "k", "h", 2, 1, 1.0, 0.1));
            Assert.Throws<ArgumentException>(() => new VerseConfig("v", 1, "c", "k", " ", 2, 1, 1.0, 0.1));
            Assert.Throws<ArgumentOutOfRangeException>(() => new VerseConfig("v", 1, "c", "k", "h", 0, 1, 1.0, 0.1));
            Assert.Throws<ArgumentException>(() => new VerseConfig("v", 1, "c", "k", "h", 5, 2, 1.0, 0.1));
            Assert.Throws<ArgumentOutOfRangeException>(() => new VerseConfig("v", 1, "c", "k", "h", 2, 1, double.NaN, 0.1));
            Assert.Throws<ArgumentOutOfRangeException>(() => new VerseConfig("v", 1, "c", "k", "h", 2, 1, 1.0, 0.0));
            Assert.Throws<ArgumentOutOfRangeException>(() => new VerseConfig("v", 1, "c", "k", "h", 2, 1, 1.0, 0.1, cpuBudgetMs: -1.0));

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

            // FFA b <= slotCount: verify SlotBotIds and SquadBotIds do NOT alias same array
            IReadOnlyList<MatchFixture> ffa12 = TournamentScheduler.BuildSchedule(allSeeds, bots6, TournamentMode.Ffa, slotCount: 12, squadSize: 1, mirrors: 2);
            ffa12.Should().HaveCount(12);
            ffa12[0].SlotBotIds.Should().NotBeSameAs(ffa12[0].SquadBotIds);
            string origSquad0 = ffa12[0].SquadBotIds[0];
            ffa12[0].SlotBotIds[0] = "mutated";
            ffa12[0].SquadBotIds[0].Should().Be(origSquad0);

            // FFA b > slotCount (6 bots, 4 slots)
            IReadOnlyList<MatchFixture> ffa4 = TournamentScheduler.BuildSchedule(allSeeds, bots6, TournamentMode.Ffa, slotCount: 4, squadSize: 1, mirrors: 2);
            ffa4.Should().HaveCount(12);
            ffa4[0].SlotBotIds.Should().NotBeSameAs(ffa4[0].SquadBotIds);
            ffa4.Should().OnlyContain(f => f.SlotBotIds.Length == 4);

            // Squads branches: b == 1, b == 2 & squadCount == 4, b < squadCount, b == squadCount, squadCount == 1, b > squadCount
            TournamentScheduler.BuildSchedule(allSeeds, new[] { "solo" }, TournamentMode.Squads, slotCount: 6, squadSize: 2, mirrors: 2)
                .Should().HaveCount(6);
            TournamentScheduler.BuildSchedule(allSeeds, new[] { "a", "b" }, TournamentMode.Squads, slotCount: 12, squadSize: 3, mirrors: 4)
                .Should().HaveCount(24);
            TournamentScheduler.BuildSchedule(allSeeds, new[] { "a", "b", "c" }, TournamentMode.Squads, slotCount: 12, squadSize: 3, mirrors: 2)
                .Should().HaveCount(12);
            TournamentScheduler.BuildSchedule(allSeeds, new[] { "a", "b", "c", "d" }, TournamentMode.Squads, slotCount: 8, squadSize: 2, mirrors: 2)
                .Should().HaveCount(12);
            TournamentScheduler.BuildSchedule(allSeeds, bots6, TournamentMode.Squads, slotCount: 3, squadSize: 3, mirrors: 2)
                .Should().HaveCount(12);

            IReadOnlyList<MatchFixture> squads6 = TournamentScheduler.BuildSchedule(allSeeds, bots6, TournamentMode.Squads, slotCount: 6, squadSize: 2, mirrors: 3);
            squads6.Should().HaveCount(18);
            squads6.Should().OnlyContain(f => f.SlotBotIds.Length == 6 && f.SquadBotIds.Length == 3 && f.SquadSize == 2);

            // Balanced appearances across bots when B > squadCount (6 bots, 3 squads/match, 6 seeds -> 3 each)
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (string b in bots6) counts[b] = 0;
            for (int i = 0; i < squads6.Count; i += 3)
            {
                foreach (string b in squads6[i].SquadBotIds)
                {
                    counts[b]++;
                }
            }
            counts.Values.Should().OnlyContain(c => c == 3);

            // Standard FNV-1a vectors including empty string offset basis
            TournamentScheduler.ComputeFnv1a(string.Empty).Should().Be(0x811C9DC5u);
            TournamentScheduler.ComputeFnv1a("a").Should().Be(0xE40C292Cu);
            TournamentScheduler.ComputeFnv1a("foobar").Should().Be(0xBF9CF968u);

            // Validation guards
            Assert.Throws<ArgumentException>(() =>
                TournamentScheduler.BuildSchedule(allSeeds, new[] { "", "  " }, TournamentMode.Ffa, slotCount: 2));
            Assert.Throws<ArgumentException>(() =>
                TournamentScheduler.BuildSchedule(new[] { default(ScenarioSeedSpec) }, bots6, TournamentMode.Ffa, slotCount: 2));
            Assert.Throws<ArgumentException>(() =>
                TournamentScheduler.BuildSchedule(allSeeds, bots6, TournamentMode.Ffa, slotCount: 4, squadSize: 2));
            Assert.Throws<ArgumentException>(() =>
                TournamentScheduler.BuildSchedule(allSeeds, bots6, TournamentMode.Squads, slotCount: 5, squadSize: 2));
        }

        [Test]
        public void MatchRunner_CoversCompletion_Timeout_ZeroTick_HostFault_StrictCpuDisabled_AndBudgetDisabled()
        {
            var cfg = new VerseConfig("duel-v1", 1, "abc123", "cat1", "net10-win-x64", 2, 1, 1.0, 0.1, cpuBudgetMs: 5.0, strictCpu: true);
            var fixture = new MatchFixture(0, "duel_arena", 42, 1, "std", new[] { "fast_a", "fast_b" }, new[] { "fast_a", "fast_b" });
            var normalBrains = new Func<long, int, byte[]>[]
            {
                (tick, slot) => new[] { (byte)(tick & 0xFF), (byte)slot },
                (tick, slot) => new[] { (byte)((tick * 2) & 0xFF), (byte)slot }
            };

            // 1. 0-tick immediate completion
            var zeroHost = new DeterministicTestHost(cfg, completeAtTick: 0);
            MatchFixtureResult zeroRes = ValhallaMatchRunner.Run(zeroHost, fixture, normalBrains, captureReplay: true);
            zeroRes.EndReason.Should().Be(MatchEndReason.Completed);
            zeroRes.TickCount.Should().Be(0);
            zeroRes.Replay!.DigestFrames.Should().BeEmpty();

            // 2. Timeout at exact maxTicks
            var timeoutHost = new DeterministicTestHost(cfg, completeAtTick: 999);
            MatchFixtureResult timeoutRes = ValhallaMatchRunner.Run(timeoutHost, fixture, normalBrains);
            timeoutRes.EndReason.Should().Be(MatchEndReason.Timeout);
            timeoutRes.TickCount.Should().Be(10);

            // 3. Brain fault identifies faulting slot
            var faultBrains = new Func<long, int, byte[]>[]
            {
                (tick, slot) => new[] { (byte)tick },
                (tick, slot) => tick == 2 ? throw new InvalidOperationException("brain exploded") : new[] { (byte)tick }
            };
            MatchFixtureResult faultRes = ValhallaMatchRunner.Run(new DeterministicTestHost(cfg, completeAtTick: 5), fixture, faultBrains);
            faultRes.EndReason.Should().Be(MatchEndReason.Faulted);
            faultRes.FaultMessage.Should().Contain("brain exploded");
            faultRes.SlotResults[0].Faulted.Should().BeFalse();
            faultRes.SlotResults[1].Faulted.Should().BeTrue();

            // 4. Host-level fault outside brain does not wrongly blame any slot
            var hostFault = new DeterministicTestHost(cfg, completeAtTick: 5, throwHostFaultAtTick: 2);
            MatchFixtureResult hostFaultRes = ValhallaMatchRunner.Run(hostFault, fixture, normalBrains);
            hostFaultRes.EndReason.Should().Be(MatchEndReason.Faulted);
            hostFaultRes.FaultMessage.Should().Contain("host physics boom");
            hostFaultRes.SlotResults[0].Faulted.Should().BeFalse();
            hostFaultRes.SlotResults[1].Faulted.Should().BeFalse();

            // 5. StrictCpu = false does NOT disqualify slow brain; StrictCpu = true with CpuBudgetMs = 0 does NOT disqualify
            var slowBrains = new Func<long, int, byte[]>[]
            {
                (tick, slot) => new[] { (byte)tick },
                (tick, slot) =>
                {
                    Thread.Sleep(15);
                    return new[] { (byte)tick };
                }
            };

            var nonStrictCfg = new VerseConfig("duel-v1", 1, "abc123", "cat1", "net10-win-x64", 2, 1, 1.0, 0.1, cpuBudgetMs: 1.0, strictCpu: false);
            MatchFixtureResult nonStrictRes = ValhallaMatchRunner.Run(new DeterministicTestHost(nonStrictCfg, completeAtTick: 2), fixture, slowBrains);
            nonStrictRes.EndReason.Should().Be(MatchEndReason.Completed);
            nonStrictRes.SlotResults[1].Disqualified.Should().BeFalse();

            var zeroBudgetCfg = new VerseConfig("duel-v1", 1, "abc123", "cat1", "net10-win-x64", 2, 1, 1.0, 0.1, cpuBudgetMs: 0.0, strictCpu: true);
            MatchFixtureResult zeroBudgetRes = ValhallaMatchRunner.Run(new DeterministicTestHost(zeroBudgetCfg, completeAtTick: 2), fixture, slowBrains);
            zeroBudgetRes.EndReason.Should().Be(MatchEndReason.Completed);
            zeroBudgetRes.SlotResults[1].Disqualified.Should().BeFalse();

            // 6. StrictCpu = true with CpuBudgetMs > 0 disqualifies slow slot
            var strictCfg = new VerseConfig("duel-v1", 1, "abc123", "cat1", "net10-win-x64", 2, 1, 1.0, 0.1, cpuBudgetMs: 1.0, strictCpu: true);
            MatchFixtureResult dqRes = ValhallaMatchRunner.Run(new DeterministicTestHost(strictCfg, completeAtTick: 5), fixture, slowBrains);
            dqRes.EndReason.Should().Be(MatchEndReason.Disqualified);
            dqRes.SlotResults[0].Disqualified.Should().BeFalse();
            dqRes.SlotResults[1].Disqualified.Should().BeTrue();
            dqRes.SlotResults[1].MaxDecisionMs.Should().BeGreaterThan(1.0);
        }

        [Test]
        public void ReplayEnvelope_AndVerifier_RejectOomBombs_Corruption_Mutations_MetadataMismatches_AndCommandDivergence()
        {
            var cfg = new VerseConfig("duel-v1", 1, "abc123", "cat1", "net10-win-x64", 2, 1, 1.0, 0.1);
            var fixture = new MatchFixture(0, "duel_arena", 42, 1, "std", new[] { "fast_a", "fast_b" }, new[] { "fast_a", "fast_b" });
            var normalBrains = new Func<long, int, byte[]>[]
            {
                (tick, slot) => new[] { (byte)(tick & 0xFF), (byte)slot },
                (tick, slot) => new[] { (byte)((tick * 2) & 0xFF), (byte)slot }
            };

            var host = new DeterministicTestHost(cfg, completeAtTick: 5);
            MatchFixtureResult completed = ValhallaMatchRunner.Run(
                host,
                fixture,
                normalBrains,
                captureReplay: true,
                submissionHashes: new[] { "hash_a", "hash_b" });

            ValhallaReplayEnvelope env = completed.Replay!;
            byte[] validBytes = env.ToBytes();
            ValhallaReplayEnvelope decoded = ValhallaReplayEnvelope.Read(validBytes);

            // Immutability check: mutating Payload copy does not affect envelope
            byte[] copyPayload = decoded.CommandFrames[0].Payload;
            byte origByte = copyPayload[0];
            copyPayload[0] = (byte)(origByte ^ 0xFF);
            decoded.CommandFrames[0].Payload[0].Should().Be(origByte);

            // RecordedSlotCommand immutability check
            byte[] srcBytes = { 1, 2, 3 };
            var recordedCmd = new RecordedSlotCommand(0, srcBytes);
            srcBytes[0] = 99;
            recordedCmd.Payload[0].Should().Be(1);
            byte[] drainedCopy = recordedCmd.Payload;
            drainedCopy[0] = 77;
            recordedCmd.Payload[0].Should().Be(1);

            // Binary verifier match
            ReplayVerifyResult matchRes = ValhallaReplayVerifier.Verify(decoded, host, fixture, normalBrains, new[] { "hash_a", "hash_b" });
            matchRes.Status.Should().Be(ReplayVerifyStatus.Match);
            matchRes.IsMatch.Should().BeTrue();

            // OOM bomb resistance: corrupt subCount, cmdCount, digCount, and string length prefix do NOT allocate multi-MB/GB!
            static byte[] BuildRawHeaderWithCount(int subCount, int cmdCount, int digCount)
            {
                using var ms = new MemoryStream();
                using var bw = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true);
                bw.Write(ValhallaReplayEnvelope.BinaryMagic);
                bw.Write(ValhallaReplayEnvelope.FormatVersion);
                bw.Write("v");
                bw.Write(1);
                bw.Write("c");
                bw.Write("k");
                bw.Write("s");
                bw.Write(42);
                bw.Write("h");
                bw.Write(0.1);
                bw.Write(subCount);
                if (subCount == 0)
                {
                    bw.Write(cmdCount);
                    if (cmdCount == 0)
                    {
                        bw.Write(digCount);
                    }
                }
                return ms.ToArray();
            }

            foreach (byte[] bomb in new[]
            {
                BuildRawHeaderWithCount(0x10000000, 0, 0),
                BuildRawHeaderWithCount(0, 0x20000000, 0),
                BuildRawHeaderWithCount(0, 0, 0x20000000)
            })
            {
                long allocBefore = GC.GetAllocatedBytesForCurrentThread();
                Assert.Throws<InvalidDataException>(() => ValhallaReplayEnvelope.Read(bomb));
                long allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
                allocDelta.Should().BeLessThan(1024 * 1024);
            }

            // Stream-bounded count exceeding remaining bytes throws EndOfStreamException without large alloc
            byte[] smallExceed = BuildRawHeaderWithCount(500, 0, 0);
            long beforeSmall = GC.GetAllocatedBytesForCurrentThread();
            Assert.Throws<EndOfStreamException>(() => ValhallaReplayEnvelope.Read(smallExceed));
            (GC.GetAllocatedBytesForCurrentThread() - beforeSmall).Should().BeLessThan(256 * 1024);

            // Non-seekable stream bomb check
            using (var nonSeek = new NonSeekableStream(BuildRawHeaderWithCount(0, 100000, 0)))
            {
                long beforeNs = GC.GetAllocatedBytesForCurrentThread();
                Assert.Throws<EndOfStreamException>(() => ValhallaReplayEnvelope.Read(nonSeek));
                (GC.GetAllocatedBytesForCurrentThread() - beforeNs).Should().BeLessThan(256 * 1024);
            }

            // Trailing bytes, corrupt magic/version, truncated stream, NaN FixedDt, negative SlotId
            byte[] withTrailing = new byte[validBytes.Length + 4];
            Buffer.BlockCopy(validBytes, 0, withTrailing, 0, validBytes.Length);
            Assert.Throws<InvalidDataException>(() => ValhallaReplayEnvelope.Read(withTrailing));

            byte[] badMagic = (byte[])validBytes.Clone();
            badMagic[0] ^= 0xFF;
            Assert.Throws<InvalidDataException>(() => ValhallaReplayEnvelope.Read(badMagic));

            byte[] badVersion = (byte[])validBytes.Clone();
            badVersion[4] = 99;
            Assert.Throws<InvalidDataException>(() => ValhallaReplayEnvelope.Read(badVersion));

            byte[] truncated = new byte[validBytes.Length / 2];
            Buffer.BlockCopy(validBytes, 0, truncated, 0, truncated.Length);
            Assert.Throws<EndOfStreamException>(() => ValhallaReplayEnvelope.Read(truncated));

            Assert.Throws<ArgumentOutOfRangeException>(() => new ReplayCommandFrame(1, -1, Array.Empty<byte>()));
            Assert.Throws<ArgumentOutOfRangeException>(() => new ValhallaReplayEnvelope(
                "v", 1, "c", "k", "s", 1, "h", double.NaN,
                Array.Empty<string>(), Array.Empty<ReplayCommandFrame>(), Array.Empty<ReplayDigestFrame>(), 0UL));

            // Craft raw bytes with NaN FixedDt and negative SlotId to verify Read() rejects them
            using (var msNaN = new MemoryStream())
            using (var bw = new BinaryWriter(msNaN))
            {
                bw.Write(ValhallaReplayEnvelope.BinaryMagic);
                bw.Write(ValhallaReplayEnvelope.FormatVersion);
                bw.Write("v"); bw.Write(1); bw.Write("c"); bw.Write("k"); bw.Write("s"); bw.Write(1); bw.Write("h");
                bw.Write(double.NaN);
                bw.Write(0); bw.Write(0); bw.Write(0); bw.Write(0UL);
                Assert.Throws<InvalidDataException>(() => ValhallaReplayEnvelope.Read(msNaN.ToArray()));
            }
            using (var msNegSlot = new MemoryStream())
            using (var bw = new BinaryWriter(msNegSlot))
            {
                bw.Write(ValhallaReplayEnvelope.BinaryMagic);
                bw.Write(ValhallaReplayEnvelope.FormatVersion);
                bw.Write("v"); bw.Write(1); bw.Write("c"); bw.Write("k"); bw.Write("s"); bw.Write(1); bw.Write("h");
                bw.Write(0.1);
                bw.Write(0);
                bw.Write(1); bw.Write(1L); bw.Write(-5); bw.Write(0);
                bw.Write(0); bw.Write(0UL);
                Assert.Throws<InvalidDataException>(() => ValhallaReplayEnvelope.Read(msNegSlot.ToArray()));
            }

            // Verify(expected, actual) rejects ALL metadata mismatches
            ValhallaReplayEnvelope CloneWith(
                string? verseId = null, int? verseRev = null, string? codeRev = null, string? catalogRev = null,
                string? scenarioId = null, int? seed = null, string? hostClass = null, double? fixedDt = null,
                IReadOnlyList<string>? subs = null, IReadOnlyList<ReplayCommandFrame>? cmds = null,
                IReadOnlyList<ReplayDigestFrame>? digs = null, ulong? finalDigest = null)
                => new ValhallaReplayEnvelope(
                    verseId ?? env.VerseId,
                    verseRev ?? env.VerseRev,
                    codeRev ?? env.CodeRev,
                    catalogRev ?? env.CatalogRev,
                    scenarioId ?? env.ScenarioId,
                    seed ?? env.Seed,
                    hostClass ?? env.HostClass,
                    fixedDt ?? env.FixedDt,
                    subs ?? env.SubmissionHashes,
                    cmds ?? env.CommandFrames,
                    digs ?? env.DigestFrames,
                    finalDigest ?? env.FinalDigest);

            ValhallaReplayVerifier.Verify(env, CloneWith(hostClass: "other")).Status.Should().Be(ReplayVerifyStatus.HostClassMismatch);
            ValhallaReplayVerifier.Verify(env, CloneWith(verseId: "other")).Status.Should().Be(ReplayVerifyStatus.MetadataMismatch);
            ValhallaReplayVerifier.Verify(env, CloneWith(verseRev: 99)).Status.Should().Be(ReplayVerifyStatus.MetadataMismatch);
            ValhallaReplayVerifier.Verify(env, CloneWith(codeRev: "other")).Status.Should().Be(ReplayVerifyStatus.MetadataMismatch);
            ValhallaReplayVerifier.Verify(env, CloneWith(catalogRev: "other")).Status.Should().Be(ReplayVerifyStatus.MetadataMismatch);
            ValhallaReplayVerifier.Verify(env, CloneWith(scenarioId: "other")).Status.Should().Be(ReplayVerifyStatus.MetadataMismatch);
            ValhallaReplayVerifier.Verify(env, CloneWith(seed: 999)).Status.Should().Be(ReplayVerifyStatus.MetadataMismatch);
            ValhallaReplayVerifier.Verify(env, CloneWith(fixedDt: 0.05)).Status.Should().Be(ReplayVerifyStatus.MetadataMismatch);
            ValhallaReplayVerifier.Verify(env, CloneWith(subs: new[] { "hash_a", "tampered" })).Status.Should().Be(ReplayVerifyStatus.MetadataMismatch);

            // CommandFrames mismatch detected even when digests match
            var mutatedCmds = new List<ReplayCommandFrame>(env.CommandFrames);
            mutatedCmds[2] = new ReplayCommandFrame(mutatedCmds[2].Tick, mutatedCmds[2].SlotId, new byte[] { 0xFF });
            ReplayVerifyResult cmdDiv = ValhallaReplayVerifier.Verify(env, CloneWith(cmds: mutatedCmds));
            cmdDiv.Status.Should().Be(ReplayVerifyStatus.Diverged);
            cmdDiv.FirstDivergentTick.Should().Be(mutatedCmds[2].Tick);

            // DigestFrames length mismatch & FinalDigest-only mismatch detected
            var shorterDigs = new List<ReplayDigestFrame>(env.DigestFrames);
            shorterDigs.RemoveAt(shorterDigs.Count - 1);
            ValhallaReplayVerifier.Verify(env, CloneWith(digs: shorterDigs)).Status.Should().Be(ReplayVerifyStatus.Diverged);
            ValhallaReplayVerifier.Verify(env, CloneWith(finalDigest: env.FinalDigest ^ 1UL)).Status.Should().Be(ReplayVerifyStatus.Diverged);

            // Verify(expected, host, fixture, brains) checks host/fixture metadata BEFORE stepping
            var diffVerseHost = new DeterministicTestHost(new VerseConfig("other-v", 1, "abc123", "cat1", "net10-win-x64", 2, 1, 1.0, 0.1), 5);
            ValhallaReplayVerifier.Verify(env, diffVerseHost, fixture, normalBrains).Status.Should().Be(ReplayVerifyStatus.MetadataMismatch);
            diffVerseHost.TickCount.Should().Be(0);

            var diffSeedFixture = new MatchFixture(0, "duel_arena", 777, 1, "std", fixture.SlotBotIds, fixture.SquadBotIds);
            var cleanHost = new DeterministicTestHost(cfg, 5);
            ValhallaReplayVerifier.Verify(env, cleanHost, diffSeedFixture, normalBrains).Status.Should().Be(ReplayVerifyStatus.MetadataMismatch);
            cleanHost.TickCount.Should().Be(0);

            // Verify(expected, host, fixture, brains, submissionHashes) checks mismatched submission hashes
            ValhallaReplayVerifier.Verify(env, cleanHost, fixture, normalBrains, new[] { "hash_a", "wrong" })
                .Status.Should().Be(ReplayVerifyStatus.MetadataMismatch);

            // Exact FirstDivergentTick on runtime divergence
            var divergentHost = new DeterministicTestHost(cfg, completeAtTick: 5, divergeAtTick: 3);
            ReplayVerifyResult divRes = ValhallaReplayVerifier.Verify(decoded, divergentHost, fixture, normalBrains);
            divRes.Status.Should().Be(ReplayVerifyStatus.Diverged);
            divRes.FirstDivergentTick.Should().Be(3);
            divRes.ExpectedDigest.Should().Be(decoded.DigestFrames[2].Digest);
            divRes.ActualDigest.Should().NotBe(divRes.ExpectedDigest);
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
            private IReadOnlyList<Func<long, int, byte[]>> _brains = Array.Empty<Func<long, int, byte[]>>();
            private readonly List<RecordedSlotCommand> _cmds = new List<RecordedSlotCommand>();
            private ulong _digest;
            private long _tick;
            private double _simTime;

            public DeterministicTestHost(VerseConfig config, int completeAtTick, int divergeAtTick = -1, int throwHostFaultAtTick = -1)
            {
                Config = config;
                _completeAtTick = completeAtTick;
                _divergeAtTick = divergeAtTick;
                _throwHostFaultAtTick = throwHostFaultAtTick;
            }

            public VerseConfig Config { get; }
            public bool IsCompleted => _tick >= _completeAtTick;
            public double SimTime => _simTime;
            public long TickCount => _tick;

            public void InitializeForFixture(MatchFixture fixture, IReadOnlyList<Func<long, int, byte[]>> slotBrains)
            {
                _brains = slotBrains;
                _tick = 0;
                _simTime = 0.0;
                _digest = (ulong)(uint)fixture.Seed ^ 0x9E3779B97F4A7C15UL;
                _cmds.Clear();
            }

            public void Step(double fixedDt, SlotDecisionMeter? decisionMeter = null)
            {
                _tick++;
                _simTime += fixedDt;
                _cmds.Clear();

                for (int slot = 0; slot < _brains.Count; slot++)
                {
                    int capturedSlot = slot;
                    byte[] payload = decisionMeter != null
                        ? decisionMeter.Measure(slot, () => _brains[capturedSlot](_tick, capturedSlot))
                        : _brains[slot](_tick, slot);

                    _cmds.Add(new RecordedSlotCommand(slot, payload));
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

            public IReadOnlyList<int> GetPlacements() => new[] { 1, 2 };
            public ulong ComputeStateDigest() => _digest;
            public IReadOnlyDictionary<string, double> ReadMetrics(int slotId)
                => new Dictionary<string, double> { { "score", _tick + slotId } };
            public IReadOnlyList<RecordedSlotCommand> DrainRecordedCommands() => _cmds.ToArray();
        }
    }
}
