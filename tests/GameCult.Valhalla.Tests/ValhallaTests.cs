using System;
using System.Collections.Generic;
using System.Threading;
using FluentAssertions;
using NUnit.Framework;

namespace GameCult.Valhalla.Tests
{
    [TestFixture]
    public sealed class ValhallaTests
    {
        [Test]
        public void OpenSkillEngine_WengLinAlg4_Math_PermutationInvariance_AndConservativeMetrics()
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
        }

        [Test]
        public void TournamentScheduler_SupportsArbitrarySlotAndSquadSizes_IsDeterministic_AndBalancesCoAppearances()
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
            allSeeds.Should().HaveCount(6);
            catalog.GetSeeds(BenchmarkSuite.Quick, "arena_alpha").Should().HaveCount(3);

            string[] bots6 = { "bot0", "bot1", "bot2", "bot3", "bot4", "bot5" };

            // Arbitrary non-12 slotCount: 2, 4, 6, 12
            IReadOnlyList<MatchFixture> ffa2 = TournamentScheduler.BuildSchedule(allSeeds, bots6, TournamentMode.Ffa, slotCount: 2, squadSize: 1, mirrors: 2);
            ffa2.Should().HaveCount(12);
            ffa2.Should().OnlyContain(f => f.SlotBotIds.Length == 2 && f.SquadSize == 1);

            IReadOnlyList<MatchFixture> squads6 = TournamentScheduler.BuildSchedule(allSeeds, bots6, TournamentMode.Squads, slotCount: 6, squadSize: 2, mirrors: 3);
            squads6.Should().HaveCount(18); // 6 seeds * 3 squads
            squads6.Should().OnlyContain(f => f.SlotBotIds.Length == 6 && f.SquadBotIds.Length == 3 && f.SquadSize == 2);

            // Determinism check
            IReadOnlyList<MatchFixture> squads6Again = TournamentScheduler.BuildSchedule(allSeeds, bots6, TournamentMode.Squads, slotCount: 6, squadSize: 2, mirrors: 3);
            for (int i = 0; i < squads6.Count; i++)
            {
                squads6[i].ScenarioId.Should().Be(squads6Again[i].ScenarioId);
                squads6[i].Seed.Should().Be(squads6Again[i].Seed);
                squads6[i].SlotBotIds.Should().Equal(squads6Again[i].SlotBotIds);
                squads6[i].SquadBotIds.Should().Equal(squads6Again[i].SquadBotIds);
            }

            // Balanced appearances across bots when B > squadCount (6 bots, 3 squads/match, 6 seeds -> 18 squad slots -> 3 each)
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (string b in bots6) counts[b] = 0;
            for (int i = 0; i < squads6.Count; i += 3) // count once per seed before mirroring
            {
                foreach (string b in squads6[i].SquadBotIds)
                {
                    counts[b]++;
                }
            }
            counts.Values.Should().OnlyContain(c => c == 3);

            // FNV-1a scenario mixing is deterministic across invocations
            TournamentScheduler.ComputeFnv1a("arena_alpha").Should().NotBe(TournamentScheduler.ComputeFnv1a("arena_beta"));
            TournamentScheduler.ComputeFnv1a("arena_alpha").Should().Be(TournamentScheduler.ComputeFnv1a("arena_alpha"));

            // Indivisible slotCount / squadSize throws
            Assert.Throws<ArgumentException>(() =>
                TournamentScheduler.BuildSchedule(allSeeds, bots6, TournamentMode.Squads, slotCount: 5, squadSize: 2));
        }

        [Test]
        public void MatchRunner_AndReplayVerifier_CoverCompletion_Timeout_Fault_StrictCpu_BinaryRoundTrip_AndDivergence()
        {
            var cfg = new VerseConfig(
                verseId: "duel-v1",
                revision: 1,
                codeRev: "abc123",
                catalogRev: "cat1",
                hostClass: "net10-win-x64",
                slotCount: 2,
                squadSize: 1,
                maxSimSeconds: 1.0,
                fixedDt: 0.1,
                cpuBudgetMs: 5.0,
                strictCpu: true);

            var fixture = new MatchFixture(0, "duel_arena", 42, 1, "std", new[] { "fast_a", "fast_b" }, new[] { "fast_a", "fast_b" });
            var normalBrains = new Func<long, int, byte[]>[]
            {
                (tick, slot) => new[] { (byte)(tick & 0xFF), (byte)slot },
                (tick, slot) => new[] { (byte)((tick * 2) & 0xFF), (byte)slot }
            };

            // 1. Completed match + replay capture + binary round-trip + Verify Match
            var host = new DeterministicTestHost(cfg, completeAtTick: 5);
            MatchFixtureResult completed = ValhallaMatchRunner.Run(
                host,
                fixture,
                normalBrains,
                captureReplay: true,
                submissionHashes: new[] { "hash_a", "hash_b" });

            completed.EndReason.Should().Be(MatchEndReason.Completed);
            completed.TickCount.Should().Be(5);
            completed.SlotResults.Should().HaveCount(2);
            completed.SlotResults[0].DecisionCalls.Should().Be(5);
            completed.SlotResults[0].Metrics["score"].Should().Be(5.0);
            completed.Replay.Should().NotBeNull();
            completed.Replay!.DigestFrames.Should().HaveCount(5);
            completed.Replay.CommandFrames.Should().HaveCount(10);

            byte[] wire = completed.Replay.ToBytes();
            ValhallaReplayEnvelope decoded = ValhallaReplayEnvelope.Read(wire);
            decoded.VerseId.Should().Be("duel-v1");
            decoded.HostClass.Should().Be("net10-win-x64");
            decoded.SubmissionHashes.Should().Equal("hash_a", "hash_b");
            decoded.CommandFrames.Should().Equal(completed.Replay.CommandFrames);
            decoded.DigestFrames.Should().Equal(completed.Replay.DigestFrames);
            decoded.FinalDigest.Should().Be(completed.Replay.FinalDigest);

            ReplayVerifyResult matchRes = ValhallaReplayVerifier.Verify(decoded, host, fixture, normalBrains);
            matchRes.Status.Should().Be(ReplayVerifyStatus.Match);
            matchRes.IsMatch.Should().BeTrue();

            // 2. HostClassMismatch refusal
            var otherHostCfg = new VerseConfig("duel-v1", 1, "abc123", "cat1", "linux-x64", 2, 1, 1.0, 0.1);
            var otherHost = new DeterministicTestHost(otherHostCfg, completeAtTick: 5);
            ReplayVerifyResult hostMismatch = ValhallaReplayVerifier.Verify(decoded, otherHost, fixture, normalBrains);
            hostMismatch.Status.Should().Be(ReplayVerifyStatus.HostClassMismatch);
            hostMismatch.ExpectedHostClass.Should().Be("net10-win-x64");
            hostMismatch.ActualHostClass.Should().Be("linux-x64");
            otherHost.TickCount.Should().Be(0); // refused before stepping

            // 3. Exact FirstDivergentTick detection
            var divergentHost = new DeterministicTestHost(cfg, completeAtTick: 5, divergeAtTick: 3);
            ReplayVerifyResult divRes = ValhallaReplayVerifier.Verify(decoded, divergentHost, fixture, normalBrains);
            divRes.Status.Should().Be(ReplayVerifyStatus.Diverged);
            divRes.FirstDivergentTick.Should().Be(3);
            divRes.ExpectedDigest.Should().Be(decoded.DigestFrames[2].Digest);
            divRes.ActualDigest.Should().NotBe(divRes.ExpectedDigest);

            // 4. Timeout when host never completes within MaxSimSeconds
            var timeoutHost = new DeterministicTestHost(cfg, completeAtTick: 999);
            MatchFixtureResult timeoutRes = ValhallaMatchRunner.Run(timeoutHost, fixture, normalBrains);
            timeoutRes.EndReason.Should().Be(MatchEndReason.Timeout);
            timeoutRes.TickCount.Should().Be(10);

            // 5. Fault capture identifies faulting slot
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

            // 6. StrictCpu disqualification
            var strictCfg = new VerseConfig("duel-v1", 1, "abc123", "cat1", "net10-win-x64", 2, 1, 1.0, 0.1, cpuBudgetMs: 1.0, strictCpu: true);
            var slowBrains = new Func<long, int, byte[]>[]
            {
                (tick, slot) => new[] { (byte)tick },
                (tick, slot) =>
                {
                    Thread.Sleep(20);
                    return new[] { (byte)tick };
                }
            };
            MatchFixtureResult dqRes = ValhallaMatchRunner.Run(new DeterministicTestHost(strictCfg, completeAtTick: 5), fixture, slowBrains);
            dqRes.EndReason.Should().Be(MatchEndReason.Disqualified);
            dqRes.SlotResults[0].Disqualified.Should().BeFalse();
            dqRes.SlotResults[1].Disqualified.Should().BeTrue();
            dqRes.SlotResults[1].MaxDecisionMs.Should().BeGreaterThan(1.0);
        }

        private sealed class DeterministicTestHost : IVerseHost<Func<long, int, byte[]>>
        {
            private readonly int _completeAtTick;
            private readonly int _divergeAtTick;
            private IReadOnlyList<Func<long, int, byte[]>> _brains = Array.Empty<Func<long, int, byte[]>>();
            private readonly List<RecordedSlotCommand> _cmds = new List<RecordedSlotCommand>();
            private ulong _digest;
            private long _tick;
            private double _simTime;

            public DeterministicTestHost(VerseConfig config, int completeAtTick, int divergeAtTick = -1)
            {
                Config = config;
                _completeAtTick = completeAtTick;
                _divergeAtTick = divergeAtTick;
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
