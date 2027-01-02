using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using GameCult.Einherjar;
using NUnit.Framework;

namespace GameCult.Hamr.Tests
{
    [TestFixture]
    public sealed class MultiSeatHamrSessionTests
    {
        private string _tempDir = string.Empty;

        [SetUp]
        public void SetUp()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "hamr-multiseat-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        [TearDown]
        public void TearDown()
        {
            try
            {
                if (Directory.Exists(_tempDir))
                {
                    Directory.Delete(_tempDir, recursive: true);
                }
            }
            catch
            {
            }
        }

        [Test]
        public void MultiSeat_TwoSeats_BarrierSync_SimultaneousTick_AndZeroCrossSeatLeakage()
        {
            // Run two identical scenarios with opposite command arrival orders (beta-before-alpha vs alpha-before-beta)
            // and verify identical deterministic execution order, ticks, post-step LastFeedback, and zero leakage.
            (List<string> traceA, HamrStepState alphaStateA, HamrStepState betaStateA) = RunArrivalOrderScenario(
                Path.Combine(_tempDir, "order_ab"),
                writeBetaFirst: false);
            (List<string> traceB, HamrStepState alphaStateB, HamrStepState betaStateB) = RunArrivalOrderScenario(
                Path.Combine(_tempDir, "order_ba"),
                writeBetaFirst: true);

            traceA.Should().Equal(traceB);
            alphaStateA.TickIndex.Should().Be(alphaStateB.TickIndex);
            betaStateA.TickIndex.Should().Be(betaStateB.TickIndex);
            alphaStateA.ObservationSummary!.Self.Position.Should().Equal(alphaStateB.ObservationSummary!.Self.Position);
            betaStateA.ObservationSummary!.Self.Position.Should().Equal(betaStateB.ObservationSummary!.Self.Position);

            // Verify simultaneous tick ordering: alpha Execute -> beta Execute -> AdvanceSimulationTick once per tick.
            traceA.Should().HaveCount(3 * 15); // 0.25s at 60Hz = 15 ticks
            for (int t = 0; t < 15; t++)
            {
                traceA[t * 3 + 0].Should().Be("exec:alpha");
                traceA[t * 3 + 1].Should().Be("exec:beta");
                traceA[t * 3 + 2].Should().Be("advance");
            }

            // Post-step LastFeedback surfaced from postObs.
            alphaStateA.ExecutionFeedback.Should().NotBeNull();
            alphaStateA.ExecutionFeedback!.Status.Should().Be(EinheriIntentStatus.InProgress);
            betaStateA.ExecutionFeedback.Should().NotBeNull();
            betaStateA.ExecutionFeedback!.Status.Should().Be(EinheriIntentStatus.Completed);

            // Zero cross-seat leakage: contacts, collisions, events, and rich descriptors strictly per seat.
            alphaStateA.SeatId.Should().Be("alpha");
            alphaStateA.SeatStatus.Should().Be(HamrSeatStatus.Active);
            alphaStateA.ObservationSummary.Contacts.Should().ContainSingle(c => c.HandleId == 1001UL);
            alphaStateA.ObservationSummary.Contacts.Should().NotContain(c => c.HandleId == 2002UL);
            alphaStateA.ObservationSummary.Self.Descriptor!.DisplayName.Should().Be("AlphaShip");
            alphaStateA.ObservationSummary.Contacts[0].Descriptor!.DisplayName.Should().Be("AlphaContact");
            alphaStateA.CollisionEvents.Should().ContainSingle(c => c.Kind == "AlphaRock");
            alphaStateA.Events.Should().Contain("alpha-only-event");
            alphaStateA.Events.Should().NotContain("beta-only-event");

            betaStateA.SeatId.Should().Be("beta");
            betaStateA.SeatStatus.Should().Be(HamrSeatStatus.Active);
            betaStateA.ObservationSummary.Contacts.Should().ContainSingle(c => c.HandleId == 2002UL);
            betaStateA.ObservationSummary.Contacts.Should().NotContain(c => c.HandleId == 1001UL);
            betaStateA.ObservationSummary.Self.Descriptor!.DisplayName.Should().Be("BetaShip");
            betaStateA.ObservationSummary.Contacts[0].Descriptor!.DisplayName.Should().Be("BetaContact");
            betaStateA.CollisionEvents.Should().ContainSingle(c => c.Kind == "BetaRock");
            betaStateA.Events.Should().Contain("beta-only-event");
            betaStateA.Events.Should().NotContain("alpha-only-event");

            // Verify root ready.json manifest vs per-seat sandboxed ready.json and schema.json.
            string rootDir = Path.Combine(_tempDir, "order_ab");
            HamrReadyState rootReady = ReadJson<HamrReadyState>(Path.Combine(rootDir, "ready.json"));
            rootReady.IsMultiSeat.Should().BeTrue();
            rootReady.SeatId.Should().BeNull();
            rootReady.Seats.Should().NotBeNull();
            rootReady.Seats!.Should().HaveCount(2);
            rootReady.Seats[0].SeatId.Should().Be("alpha");
            rootReady.Seats[0].ActorId.Should().Be(10u);
            rootReady.Seats[0].TeamId.Should().Be(1u);
            rootReady.Seats[1].SeatId.Should().Be("beta");
            rootReady.Seats[1].ActorId.Should().Be(20u);
            rootReady.Seats[1].TeamId.Should().Be(2u);

            string alphaReadyRaw = File.ReadAllText(Path.Combine(rootDir, "seats", "alpha", "ready.json"));
            alphaReadyRaw.Should().NotContain("\"seats\"");
            alphaReadyRaw.Should().NotContain("beta");
            HamrReadyState alphaReady = JsonSerializer.Deserialize<HamrReadyState>(alphaReadyRaw, HamrJson.SerializerOptions)!;
            alphaReady.IsMultiSeat.Should().BeTrue();
            alphaReady.SeatId.Should().Be("alpha");
            alphaReady.Seats.Should().BeNull();
            File.Exists(Path.Combine(rootDir, "seats", "alpha", "schema.json")).Should().BeTrue();
            File.Exists(Path.Combine(rootDir, "seats", "beta", "schema.json")).Should().BeTrue();

            // When postObs.LastFeedback.Status == None, Execute()'s feedback is preserved (not overwritten).
            var noneFeedbackHost = CreateTwoSeatHost();
            var noneSession = new HamrSession(
                noneFeedbackHost,
                new HamrSessionOptions(Path.Combine(_tempDir, "none_fb")) { DefaultCaptureMode = HamrCaptureMode.None, EnableVideoEncoding = false },
                EinherjarRegistry.Default,
                new FfmpegFrameRecorder(probeOnInit: false));
            noneSession.BeginSession();
            WriteSeatCmd(noneSession, "alpha", 1, new HamrStepCommand { DurationS = 0.05, Mode = HamrMode.Intent, Intent = new HamrIntentDto { Kind = TacticalIntentKind.Hold } });
            WriteSeatCmd(noneSession, "beta", 1, new HamrStepCommand { DurationS = 0.05, Mode = HamrMode.Intent, Intent = new HamrIntentDto { Kind = TacticalIntentKind.Hold } });
            PumpStep(noneSession, noneFeedbackHost, simDt: 1.0 / 60.0);
            ReadSeatState(noneSession, "alpha", 1).ExecutionFeedback!.Status.Should().Be(EinheriIntentStatus.Accepted);
        }

        [Test]
        public void MultiSeat_MinDuration_AndOpaquePeerWindowEnded_OnBreakWhenAndBranchInterrupt()
        {
            var host = CreateTwoSeatHost();
            var options = new HamrSessionOptions(_tempDir)
            {
                DefaultCaptureMode = HamrCaptureMode.None,
                EnableVideoEncoding = false,
                MaxWindowDurationSec = 2.0
            };
            var session = new HamrSession(host, options, EinherjarRegistry.Default, new FfmpegFrameRecorder(probeOnInit: false));
            session.BeginSession();
            session.Phase.Should().Be(HamrSessionPhase.IdleWaitingForCommand);

            // Step 1: Min duration governs synchronized window (alpha 1.0s, beta 0.25s -> runs 0.25s).
            WriteSeatCmd(session, "alpha", 1, new HamrStepCommand
            {
                DurationS = 1.0,
                Mode = HamrMode.Intent,
                Intent = new HamrIntentDto { Kind = TacticalIntentKind.Hold }
            });
            WriteSeatCmd(session, "beta", 1, new HamrStepCommand
            {
                DurationS = 0.25,
                Mode = HamrMode.Intent,
                Intent = new HamrIntentDto { Kind = TacticalIntentKind.Hold }
            });
            PumpStep(session, host, simDt: 1.0 / 60.0);

            HamrStepState alpha1 = ReadSeatState(session, "alpha", 1);
            HamrStepState beta1 = ReadSeatState(session, "beta", 1);
            alpha1.WindowEndReason.Should().Be(HamrWindowEndReason.PeerWindowEnded);
            alpha1.BreakRuleTriggered.Should().BeNull();
            alpha1.InterruptBranch.Should().BeNull();
            beta1.WindowEndReason.Should().Be(HamrWindowEndReason.DurationElapsed);
            host.AdvanceTicks.Should().Be(15);

            // Step 2: break_when on alpha stops both; beta receives opaque PeerWindowEnded with null rule/branch.
            host.SeatList[0].ActorImpl.Health = 0.2f;
            WriteSeatCmd(session, "alpha", 2, new HamrStepCommand
            {
                DurationS = 1.0,
                Mode = HamrMode.Intent,
                Intent = new HamrIntentDto { Kind = TacticalIntentKind.Hold },
                BreakWhen = new List<HamrBreakRuleDto>
                {
                    new HamrBreakRuleDto { Name = "secret_low_hp", When = "self.health < 0.3" }
                }
            });
            WriteSeatCmd(session, "beta", 2, new HamrStepCommand
            {
                DurationS = 1.0,
                Mode = HamrMode.Intent,
                Intent = new HamrIntentDto { Kind = TacticalIntentKind.Hold }
            });
            PumpStep(session, host, simDt: 1.0 / 60.0);

            HamrStepState alpha2 = ReadSeatState(session, "alpha", 2);
            HamrStepState beta2 = ReadSeatState(session, "beta", 2);
            alpha2.WindowEndReason.Should().Be(HamrWindowEndReason.BreakWhen);
            alpha2.BreakRuleTriggered.Should().Be("secret_low_hp");
            beta2.WindowEndReason.Should().Be(HamrWindowEndReason.PeerWindowEnded);
            beta2.BreakRuleTriggered.Should().BeNull();
            beta2.InterruptBranch.Should().BeNull();
            File.ReadAllText(Path.Combine(session.GetSeatDir("beta"), "state_0002.json"))
                .Should().NotContain("secret_low_hp");

            // Step 3: branch_interrupt on beta stops both; alpha receives opaque PeerWindowEnded.
            host.SeatList[1].ActorImpl.Health = 0.15f;
            var interruptPolicy = new HamrPolicyDto
            {
                Name = "beta_strat",
                InterruptOnInitialTick = true,
                Branches = new List<HamrPolicyBranchDto>
                {
                    new HamrPolicyBranchDto
                    {
                        Name = "beta_secret_branch",
                        When = "self.health < 0.25",
                        Interrupt = true,
                        Action = new HamrPolicyActionDto { Kind = TacticalIntentKind.Hold }
                    },
                    new HamrPolicyBranchDto
                    {
                        Name = "fallback",
                        Action = new HamrPolicyActionDto { Kind = TacticalIntentKind.Hold }
                    }
                }
            };
            WriteSeatCmd(session, "alpha", 3, new HamrStepCommand
            {
                DurationS = 1.0,
                Mode = HamrMode.Intent,
                Intent = new HamrIntentDto { Kind = TacticalIntentKind.Hold }
            });
            WriteSeatCmd(session, "beta", 3, new HamrStepCommand
            {
                DurationS = 1.0,
                Mode = HamrMode.Policy,
                Policy = interruptPolicy
            });
            PumpStep(session, host, simDt: 1.0 / 60.0);

            HamrStepState alpha3 = ReadSeatState(session, "alpha", 3);
            HamrStepState beta3 = ReadSeatState(session, "beta", 3);
            beta3.WindowEndReason.Should().Be(HamrWindowEndReason.BranchInterrupt);
            beta3.InterruptBranch.Should().Be("beta_secret_branch");
            alpha3.WindowEndReason.Should().Be(HamrWindowEndReason.PeerWindowEnded);
            alpha3.BreakRuleTriggered.Should().BeNull();
            alpha3.InterruptBranch.Should().BeNull();
            File.ReadAllText(Path.Combine(session.GetSeatDir("alpha"), "state_0003.json"))
                .Should().NotContain("beta_secret_branch");

            // Step 4: Simultaneous break_when triggers on same tick report each seat's own trigger symmetrically.
            WriteSeatCmd(session, "alpha", 4, new HamrStepCommand
            {
                DurationS = 1.0,
                Mode = HamrMode.Intent,
                Intent = new HamrIntentDto { Kind = TacticalIntentKind.Hold },
                BreakWhen = new List<HamrBreakRuleDto>
                {
                    new HamrBreakRuleDto { Name = "alpha_rule", When = "self.health < 0.5" }
                }
            });
            WriteSeatCmd(session, "beta", 4, new HamrStepCommand
            {
                DurationS = 1.0,
                Mode = HamrMode.Intent,
                Intent = new HamrIntentDto { Kind = TacticalIntentKind.Hold },
                BreakWhen = new List<HamrBreakRuleDto>
                {
                    new HamrBreakRuleDto { Name = "beta_rule", When = "self.health < 0.5" }
                }
            });
            PumpStep(session, host, simDt: 1.0 / 60.0);

            HamrStepState alpha4 = ReadSeatState(session, "alpha", 4);
            HamrStepState beta4 = ReadSeatState(session, "beta", 4);
            alpha4.WindowEndReason.Should().Be(HamrWindowEndReason.BreakWhen);
            alpha4.BreakRuleTriggered.Should().Be("alpha_rule");
            beta4.WindowEndReason.Should().Be(HamrWindowEndReason.BreakWhen);
            beta4.BreakRuleTriggered.Should().Be("beta_rule");
        }

        [Test]
        public void MultiSeat_TransactionalCompileError_AbortsStepWithoutLeakingDiagnostics()
        {
            var host = CreateTwoSeatHost();
            var options = new HamrSessionOptions(_tempDir)
            {
                DefaultCaptureMode = HamrCaptureMode.None,
                EnableVideoEncoding = false,
                PrivilegedSeatIds = { "alpha" }
            };
            var session = new HamrSession(host, options, EinherjarRegistry.Default, new FfmpegFrameRecorder(probeOnInit: false));
            session.BeginSession();

            // Step 1: Install valid policies on both seats.
            const string validPolicy = """
                policy "steady":
                    if self.health > 0.0:
                        hold()
                    else:
                        hold()
                """;
            WriteSeatCmd(session, "alpha", 1, new HamrStepCommand { DurationS = 0.1, Mode = HamrMode.Policy, PolicySource = validPolicy });
            WriteSeatCmd(session, "beta", 1, new HamrStepCommand { DurationS = 0.1, Mode = HamrMode.Policy, PolicySource = validPolicy });
            PumpStep(session, host, simDt: 1.0 / 60.0);
            int ticksAfterStep1 = host.AdvanceTicks;
            ticksAfterStep1.Should().BeGreaterThan(0);

            // Step 2: Alpha submits valid command + DevOp, Beta submits invalid policy syntax.
            WriteSeatCmd(session, "alpha", 2, new HamrStepCommand
            {
                DurationS = 0.5,
                Mode = HamrMode.Policy,
                DevOps = new List<HamrDevOp> { new HamrDevOp { CustomOp = "should_not_run" } }
            });
            WriteSeatCmd(session, "beta", 2, new HamrStepCommand
            {
                DurationS = 0.5,
                Mode = HamrMode.Policy,
                PolicySource = "policy broken:\n  when nonexistent_sensor > 5:\n    hold()\n"
            });

            session.StepProcessFrame(1.0 / 60.0);
            session.Phase.Should().Be(HamrSessionPhase.IdleWaitingForCommand);
            session.IsSimulationPaused.Should().BeTrue();
            session.GetSeatNextStepIndex("beta").Should().Be(3);
            session.GetSeatNextStepIndex("alpha").Should().Be(2);

            // Zero DevOps and zero ticks ran; alpha's cmd_0002 is NOT consumed.
            host.AdvanceTicks.Should().Be(ticksAfterStep1);
            host.SeatList[0].DevOpsApplied.Should().BeEmpty();
            host.SeatList[1].DevOpsApplied.Should().BeEmpty();
            File.Exists(Path.Combine(session.GetSeatDir("alpha"), "state_0002.json")).Should().BeFalse();

            HamrStepState beta2 = ReadSeatState(session, "beta", 2);
            beta2.WindowEndReason.Should().Be(HamrWindowEndReason.PolicyCompileError);
            beta2.PolicyTelemetry.Should().NotBeNull();
            beta2.PolicyTelemetry!.CompileError.Should().NotBeNullOrEmpty();

            // Step 3: Beta repairs its command at cmd_0003 while alpha's staged cmd_0002 remains queued at the barrier.
            WriteSeatCmd(session, "beta", 3, new HamrStepCommand { DurationS = 0.5, Mode = HamrMode.Policy });
            PumpStep(session, host, simDt: 1.0 / 60.0);

            host.SeatList[0].DevOpsApplied.Should().ContainSingle(op => op.CustomOp == "should_not_run");
            HamrStepState alpha2 = ReadSeatState(session, "alpha", 2);
            HamrStepState beta3 = ReadSeatState(session, "beta", 3);
            alpha2.WindowEndReason.Should().Be(HamrWindowEndReason.DurationElapsed);
            alpha2.PolicyTelemetry!.PolicyName.Should().Be("steady");
            beta3.WindowEndReason.Should().Be(HamrWindowEndReason.DurationElapsed);
            beta3.PolicyTelemetry!.PolicyName.Should().Be("steady");
        }

        [Test]
        public void MultiSeat_SeatTimeoutPolicy_HoldOnce_AndForfeit()
        {
            // Part A: HoldOnce
            string holdDir = Path.Combine(_tempDir, "hold_once");
            var holdHost = CreateTwoSeatHost();
            var holdOptions = new HamrSessionOptions(holdDir)
            {
                DefaultCaptureMode = HamrCaptureMode.None,
                EnableVideoEncoding = false,
                SeatCommandTimeoutSec = 1.0,
                SeatTimeoutPolicy = HamrSeatTimeoutPolicy.HoldOnce
            };
            var holdSession = new HamrSession(holdHost, holdOptions, EinherjarRegistry.Default, new FfmpegFrameRecorder(probeOnInit: false));
            holdSession.BeginSession();

            // With 0 seats submitted, HoldOnce must NOT fire SeatCommandTimeoutSec (only partial submission starts barrier wait).
            holdSession.StepProcessFrame(1.5);
            holdSession.Phase.Should().Be(HamrSessionPhase.IdleWaitingForCommand);

            // Alpha submits 0.5s MoveTo; Beta does not submit.
            WriteSeatCmd(holdSession, "alpha", 1, new HamrStepCommand
            {
                DurationS = 0.5,
                Mode = HamrMode.Intent,
                Intent = new HamrIntentDto { Kind = TacticalIntentKind.MoveTo, Position = new[] { 10f, 0f, 0f } }
            });

            // Wait 0.5s -> still waiting at barrier.
            holdSession.StepProcessFrame(0.5);
            holdSession.Phase.Should().Be(HamrSessionPhase.IdleWaitingForCommand);

            // Wait exact remaining 0.5s (total 1.0s == SeatCommandTimeoutSec) -> timeout fires, barrier releases with full 0.5s duration!
            holdSession.StepProcessFrame(0.5);
            holdSession.Phase.Should().Be(HamrSessionPhase.RunningWindow);

            int ticks = 0;
            while (holdSession.Phase == HamrSessionPhase.RunningWindow && ticks < 200)
            {
                holdSession.StepSimulationTick(1.0 / 60.0);
                holdSession.StepProcessFrame(1.0 / 60.0);
                ticks++;
            }
            ticks.Should().Be(30); // Full 0.5s, NOT shrunk by timed-out beta!

            HamrStepState alphaHold1 = ReadSeatState(holdSession, "alpha", 1);
            HamrStepState betaHold1 = ReadSeatState(holdSession, "beta", 1);
            alphaHold1.SeatStatus.Should().Be(HamrSeatStatus.Active);
            alphaHold1.WindowEndReason.Should().Be(HamrWindowEndReason.DurationElapsed);
            betaHold1.SeatStatus.Should().Be(HamrSeatStatus.TimedOutHold);
            betaHold1.ActiveIntentKind.Should().Be(TacticalIntentKind.Hold);
            holdHost.StatusChanges.Should().BeEmpty();

            // Late cmd_0001.json on beta must be ignored; step 2 requires cmd_0002.json from both (beta restored to Active).
            WriteSeatCmd(holdSession, "beta", 1, new HamrStepCommand { DurationS = 0.1, Quit = true });
            WriteSeatCmd(holdSession, "alpha", 2, new HamrStepCommand
            {
                DurationS = 0.1,
                Mode = HamrMode.Intent,
                Intent = new HamrIntentDto { Kind = TacticalIntentKind.Hold }
            });
            holdSession.StepProcessFrame(0.1);
            holdSession.Phase.Should().Be(HamrSessionPhase.IdleWaitingForCommand); // Waiting for beta's cmd_0002

            WriteSeatCmd(holdSession, "beta", 2, new HamrStepCommand
            {
                DurationS = 0.1,
                Mode = HamrMode.Intent,
                Intent = new HamrIntentDto { Kind = TacticalIntentKind.MoveTo, Position = new[] { 5f, 0f, 0f } }
            });
            PumpStep(holdSession, holdHost, simDt: 1.0 / 60.0);
            HamrStepState betaHold2 = ReadSeatState(holdSession, "beta", 2);
            betaHold2.SeatStatus.Should().Be(HamrSeatStatus.Active);
            betaHold2.ActiveIntentKind.Should().Be(TacticalIntentKind.MoveTo);

            // Part B: Forfeit
            string forfeitDir = Path.Combine(_tempDir, "forfeit");
            var forfeitHost = CreateTwoSeatHost();
            var forfeitOptions = new HamrSessionOptions(forfeitDir)
            {
                DefaultCaptureMode = HamrCaptureMode.None,
                EnableVideoEncoding = false,
                SeatCommandTimeoutSec = 1.0,
                SeatTimeoutPolicy = HamrSeatTimeoutPolicy.Forfeit
            };
            var forfeitSession = new HamrSession(forfeitHost, forfeitOptions, EinherjarRegistry.Default, new FfmpegFrameRecorder(probeOnInit: false));
            forfeitSession.BeginSession();

            WriteSeatCmd(forfeitSession, "alpha", 1, new HamrStepCommand
            {
                DurationS = 0.25,
                Mode = HamrMode.Intent,
                Intent = new HamrIntentDto { Kind = TacticalIntentKind.Hold }
            });
            forfeitSession.StepProcessFrame(1.1);
            forfeitSession.Phase.Should().Be(HamrSessionPhase.RunningWindow);
            forfeitHost.StatusChanges.Should().ContainSingle(x => x.SeatId == "beta" && x.Status == HamrSeatStatus.Forfeited);

            while (forfeitSession.Phase == HamrSessionPhase.RunningWindow)
            {
                forfeitSession.StepSimulationTick(1.0 / 60.0);
                forfeitSession.StepProcessFrame(1.0 / 60.0);
            }
            ReadSeatState(forfeitSession, "beta", 1).SeatStatus.Should().Be(HamrSeatStatus.Forfeited);

            // Step 2: Alpha submits alone -> barrier releases immediately without waiting for forfeited beta.
            WriteSeatCmd(forfeitSession, "alpha", 2, new HamrStepCommand
            {
                DurationS = 0.1,
                Mode = HamrMode.Intent,
                Intent = new HamrIntentDto { Kind = TacticalIntentKind.Hold }
            });
            forfeitSession.StepProcessFrame(0.016);
            forfeitSession.Phase.Should().Be(HamrSessionPhase.RunningWindow);
            while (forfeitSession.Phase == HamrSessionPhase.RunningWindow)
            {
                forfeitSession.StepSimulationTick(1.0 / 60.0);
                forfeitSession.StepProcessFrame(1.0 / 60.0);
            }

            // Step 3: Alpha also fails to submit -> all seats forfeited -> session exits cleanly.
            forfeitSession.StepProcessFrame(1.1);
            forfeitSession.Phase.Should().Be(HamrSessionPhase.Done);
            forfeitHost.QuitRequested.Should().BeTrue();
            forfeitHost.StatusChanges.Should().Contain(x => x.SeatId == "alpha" && x.Status == HamrSeatStatus.Forfeited);
        }

        [Test]
        public void MultiSeat_SeatQuitPolicy_SeatDisconnect_AndTerminateSession()
        {
            // Part A: SeatDisconnect
            string discDir = Path.Combine(_tempDir, "disconnect");
            var discHost = CreateTwoSeatHost();
            var discOptions = new HamrSessionOptions(discDir)
            {
                DefaultCaptureMode = HamrCaptureMode.None,
                EnableVideoEncoding = false,
                SeatQuitPolicy = HamrSeatQuitPolicy.SeatDisconnect
            };
            var discSession = new HamrSession(discHost, discOptions, EinherjarRegistry.Default, new FfmpegFrameRecorder(probeOnInit: false));
            discSession.BeginSession();

            WriteSeatCmd(discSession, "alpha", 1, new HamrStepCommand
            {
                DurationS = 0.1,
                Mode = HamrMode.Intent,
                Intent = new HamrIntentDto { Kind = TacticalIntentKind.Hold }
            });
            WriteSeatCmd(discSession, "beta", 1, new HamrStepCommand
            {
                DurationS = 0.1,
                Quit = true
            });
            PumpStep(discSession, discHost, simDt: 1.0 / 60.0);

            discSession.Phase.Should().Be(HamrSessionPhase.IdleWaitingForCommand);
            discHost.QuitRequested.Should().BeFalse();
            discHost.StatusChanges.Should().ContainSingle(x => x.SeatId == "beta" && x.Status == HamrSeatStatus.Quit);
            ReadSeatState(discSession, "beta", 1).Quit.Should().BeTrue();
            ReadSeatState(discSession, "beta", 1).SeatStatus.Should().Be(HamrSeatStatus.Quit);
            ReadSeatState(discSession, "alpha", 1).Quit.Should().BeFalse();
            ReadSeatState(discSession, "alpha", 1).SeatStatus.Should().Be(HamrSeatStatus.Active);

            // Step 2: Alpha continues solo while already-Quit Beta receives no further snapshots.
            WriteSeatCmd(discSession, "alpha", 2, new HamrStepCommand
            {
                DurationS = 0.1,
                Mode = HamrMode.Intent,
                Intent = new HamrIntentDto { Kind = TacticalIntentKind.MoveTo, Position = new[] { 20f, 0f, 0f } }
            });
            PumpStep(discSession, discHost, simDt: 1.0 / 60.0);
            File.Exists(Path.Combine(discSession.GetSeatDir("beta"), "state_0002.json")).Should().BeFalse();
            discSession.GetSeatNextStepIndex("beta").Should().Be(2);
            ReadSeatState(discSession, "alpha", 2).ActiveIntentKind.Should().Be(TacticalIntentKind.MoveTo);

            // Step 3: Last active seat quits -> session terminates.
            WriteSeatCmd(discSession, "alpha", 3, new HamrStepCommand { DurationS = 0.0, Quit = true });
            discSession.StepProcessFrame(1.0 / 60.0);
            discSession.Phase.Should().Be(HamrSessionPhase.Done);
            discHost.QuitRequested.Should().BeTrue();

            // Part B: TerminateSession
            string termDir = Path.Combine(_tempDir, "terminate");
            var termHost = CreateTwoSeatHost();
            var termOptions = new HamrSessionOptions(termDir)
            {
                DefaultCaptureMode = HamrCaptureMode.None,
                EnableVideoEncoding = false,
                SeatQuitPolicy = HamrSeatQuitPolicy.TerminateSession
            };
            var termSession = new HamrSession(termHost, termOptions, EinherjarRegistry.Default, new FfmpegFrameRecorder(probeOnInit: false));
            termSession.BeginSession();

            WriteSeatCmd(termSession, "alpha", 1, new HamrStepCommand
            {
                DurationS = 0.1,
                Mode = HamrMode.Intent,
                Intent = new HamrIntentDto { Kind = TacticalIntentKind.Hold }
            });
            WriteSeatCmd(termSession, "beta", 1, new HamrStepCommand
            {
                DurationS = 0.0,
                Quit = true
            });
            termSession.StepProcessFrame(1.0 / 60.0);

            termSession.Phase.Should().Be(HamrSessionPhase.Done);
            termHost.QuitRequested.Should().BeTrue();
            ReadSeatState(termSession, "alpha", 1).Quit.Should().BeTrue();
            ReadSeatState(termSession, "beta", 1).Quit.Should().BeTrue();
        }

        [Test]
        public void MultiSeat_ConstructorValidation_RejectsInvalidAndCaseInsensitiveDuplicateSeatIds()
        {
            HamrSession.IsValidSeatId("alpha").Should().BeTrue();
            HamrSession.IsValidSeatId("AZaz09_-").Should().BeTrue();
            HamrSession.IsValidSeatId(new string('a', 32)).Should().BeTrue();

            HamrSession.IsValidSeatId(null).Should().BeFalse();
            HamrSession.IsValidSeatId("").Should().BeFalse();
            HamrSession.IsValidSeatId("..").Should().BeFalse();
            HamrSession.IsValidSeatId("a/b").Should().BeFalse();
            HamrSession.IsValidSeatId("a\\b").Should().BeFalse();
            HamrSession.IsValidSeatId("seat 1").Should().BeFalse();
            HamrSession.IsValidSeatId("seat.1").Should().BeFalse();
            HamrSession.IsValidSeatId(new string('a', 33)).Should().BeFalse();

            var opts = new HamrSessionOptions(_tempDir);

            // Empty Seats
            Action emptyAct = () => new HamrSession(new FakeMultiSeatHost(Array.Empty<FakeHamrSeat>()), opts);
            emptyAct.Should().Throw<ArgumentException>();

            // Invalid SeatIds
            foreach (string badId in new[] { "", "..", "a/b", "a\\b", "bad id", new string('z', 33) })
            {
                var badHost = new FakeMultiSeatHost(new[] { new FakeHamrSeat(badId, 1u, 1u) });
                Action badAct = () => new HamrSession(badHost, opts);
                badAct.Should().Throw<ArgumentException>($"seat_id '{badId}' must be rejected");
            }

            // Case-insensitive duplicate ("Alpha" vs "alpha")
            var dupHost = new FakeMultiSeatHost(new[]
            {
                new FakeHamrSeat("Alpha", 1u, 1u),
                new FakeHamrSeat("alpha", 2u, 2u)
            });
            Action dupAct = () => new HamrSession(dupHost, opts);
            dupAct.Should().Throw<ArgumentException>();

            // GetSeatDir rejects unknown seat_id
            var validSession = new HamrSession(CreateTwoSeatHost(), opts, EinherjarRegistry.Default, new FfmpegFrameRecorder(probeOnInit: false));
            Action unknownSeat = () => validSession.GetSeatDir("gamma");
            unknownSeat.Should().Throw<ArgumentException>();
        }

        [Test]
        public void HamrStepPy_MultiSeatFlags_SeatDir_ListSeats_SchemaFallback_AndRootManifestGuard()
        {
            string scriptPath = LocateHamrStepPy();
            File.Exists(scriptPath).Should().BeTrue($"expected hamr_step.py at {scriptPath}");

            var host = CreateTwoSeatHost();
            var options = new HamrSessionOptions(_tempDir)
            {
                DefaultCaptureMode = HamrCaptureMode.None,
                EnableVideoEncoding = false,
                PrivilegedSeatIds = { "alpha" }
            };
            var session = new HamrSession(host, options, EinherjarRegistry.Default, new FfmpegFrameRecorder(probeOnInit: false));
            session.BeginSession();

            // 1. --list-seats prints root seats array and exits 0.
            (int listCode, string listOut, string listErr) = RunPython(scriptPath, $"--session-dir \"{_tempDir}\" --list-seats");
            listCode.Should().Be(0, listErr);
            using (JsonDocument doc = JsonDocument.Parse(listOut))
            {
                doc.RootElement.ValueKind.Should().Be(JsonValueKind.Array);
                doc.RootElement.GetArrayLength().Should().Be(2);
                doc.RootElement[0].GetProperty("seat_id").GetString().Should().Be("alpha");
                doc.RootElement[1].GetProperty("seat_id").GetString().Should().Be("beta");
            }

            // 2. Root manifest guard: targeting multi-seat root without --seat exits non-zero listing available seat_ids.
            (int guardCode, _, string guardErr) = RunPython(
                scriptPath,
                $"--session-dir \"{_tempDir}\" --mode intent --intent hold --duration 0");
            guardCode.Should().NotBe(0);
            guardErr.Should().Contain("alpha");
            guardErr.Should().Contain("beta");

            // 3. --seat with --seat-dir is rejected.
            string betaDir = session.GetSeatDir("beta");
            (int clashCode, _, _) = RunPython(scriptPath, $"--seat-dir \"{betaDir}\" --seat beta --schema");
            clashCode.Should().NotBe(0);

            // 4. --schema works with --session-dir --seat, AND falls back to local schema.json when ready.json has a dead host path.
            (int schemaCodeA, string schemaOutA, string schemaErrA) = RunPython(
                scriptPath,
                $"--session-dir \"{_tempDir}\" --seat alpha --schema");
            schemaCodeA.Should().Be(0, schemaErrA);
            schemaOutA.Should().Contain("intent_kinds");

            string betaReadyPath = Path.Combine(betaDir, "ready.json");
            HamrReadyState betaReady = ReadJson<HamrReadyState>(betaReadyPath);
            betaReady.SchemaPath = Path.Combine(_tempDir, "nonexistent_host_mount", "schema.json");
            HamrSession.WriteJsonAtomic(betaReadyPath, betaReady);

            (int schemaCodeB, string schemaOutB, string schemaErrB) = RunPython(
                scriptPath,
                $"--seat-dir \"{betaDir}\" --schema");
            schemaCodeB.Should().Be(0, schemaErrB);
            schemaOutB.Should().Contain("intent_kinds");

            // 5. Drive a real synchronized step using --session-dir --seat alpha and --seat-dir <betaDir>.
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            Task pumpTask = Task.Run(() =>
            {
                while (!cts.IsCancellationRequested && session.NextStepIndex < 2)
                {
                    if (session.Phase == HamrSessionPhase.RunningWindow)
                    {
                        session.StepSimulationTick(1.0 / 60.0);
                    }
                    session.StepProcessFrame(1.0 / 60.0);
                    Thread.Sleep(5);
                }
            });

            Task<(int, string, string)> alphaCli = Task.Run(() => RunPython(
                scriptPath,
                $"--session-dir \"{_tempDir}\" --seat alpha --mode intent --intent hold --duration 0.1 --timeout 10"));
            Task<(int, string, string)> betaCli = Task.Run(() => RunPython(
                scriptPath,
                $"--seat-dir \"{betaDir}\" --mode intent --intent hold --duration 0.1 --timeout 10"));

            Task.WaitAll(new Task[] { alphaCli, betaCli, pumpTask }, TimeSpan.FromSeconds(15)).Should().BeTrue();
            alphaCli.Result.Item1.Should().Be(0, alphaCli.Result.Item3);
            betaCli.Result.Item1.Should().Be(0, betaCli.Result.Item3);
            alphaCli.Result.Item2.Should().Contain("\"seat_id\": \"alpha\"");
            betaCli.Result.Item2.Should().Contain("\"seat_id\": \"beta\"");
        }

        [Test]
        public void MaxWindowDurationSec_SingleSeat_AndMultiSeatAllExceedCap_EmitDurationElapsedNotPeerWindowEnded()
        {
            // Part A: Legacy single-seat IHamrHost with duration_s > MaxWindowDurationSec emits DurationElapsed (never PeerWindowEnded).
            string singleDir = Path.Combine(_tempDir, "single_cap");
            var singleHost = new FakeLegacySingleSeatHost();
            var singleOpts = new HamrSessionOptions(singleDir)
            {
                DefaultCaptureMode = HamrCaptureMode.None,
                EnableVideoEncoding = false,
                MaxWindowDurationSec = 0.25
            };
            var singleSession = new HamrSession(singleHost, singleOpts, EinherjarRegistry.Default, new FfmpegFrameRecorder(probeOnInit: false));
            singleSession.BeginSession();

            HamrSession.WriteJsonAtomic(Path.Combine(singleDir, "cmd_0001.json"), new HamrStepCommand
            {
                DurationS = 1.0,
                Mode = HamrMode.Intent,
                Intent = new HamrIntentDto { Kind = TacticalIntentKind.Hold }
            });
            int singleTicks = 0;
            while (singleSession.NextStepIndex < 2 && singleTicks < 200)
            {
                if (singleSession.Phase == HamrSessionPhase.RunningWindow)
                {
                    singleSession.StepSimulationTick(1.0 / 60.0);
                    singleTicks++;
                }
                singleSession.StepProcessFrame(1.0 / 60.0);
            }
            singleTicks.Should().Be(15); // Clamped to 0.25s, not 1.0s (60 ticks)
            HamrStepState singleState = ReadJson<HamrStepState>(Path.Combine(singleDir, "state_0001.json"));
            singleState.WindowEndReason.Should().Be(HamrWindowEndReason.DurationElapsed);
            singleState.SeatId.Should().BeNull();

            // Part B: Multi-seat where all seats exceed MaxWindowDurationSec emits DurationElapsed to all seats (kills M7).
            string multiDir = Path.Combine(_tempDir, "multi_cap");
            var host = CreateTwoSeatHost();
            var multiOpts = new HamrSessionOptions(multiDir)
            {
                DefaultCaptureMode = HamrCaptureMode.None,
                EnableVideoEncoding = false,
                MaxWindowDurationSec = 0.25
            };
            var session = new HamrSession(host, multiOpts, EinherjarRegistry.Default, new FfmpegFrameRecorder(probeOnInit: false));
            session.BeginSession();

            WriteSeatCmd(session, "alpha", 1, new HamrStepCommand
            {
                DurationS = 1.0,
                Mode = HamrMode.Intent,
                Intent = new HamrIntentDto { Kind = TacticalIntentKind.Hold }
            });
            WriteSeatCmd(session, "beta", 1, new HamrStepCommand
            {
                DurationS = 0.5,
                Mode = HamrMode.Intent,
                Intent = new HamrIntentDto { Kind = TacticalIntentKind.Hold }
            });
            PumpStep(session, host, simDt: 1.0 / 60.0);

            host.AdvanceTicks.Should().Be(15); // Clamped to 0.25s (15 ticks at 60Hz)
            HamrStepState alpha1 = ReadSeatState(session, "alpha", 1);
            HamrStepState beta1 = ReadSeatState(session, "beta", 1);
            alpha1.WindowEndReason.Should().Be(HamrWindowEndReason.DurationElapsed);
            beta1.WindowEndReason.Should().Be(HamrWindowEndReason.DurationElapsed);

            // Part C: Multi-seat where one seat is below cap (0.1s) and one exceeds cap (1.0s):
            // shorter seat gets DurationElapsed, capped-longer seat gets PeerWindowEnded.
            WriteSeatCmd(session, "alpha", 2, new HamrStepCommand
            {
                DurationS = 1.0,
                Mode = HamrMode.Intent,
                Intent = new HamrIntentDto { Kind = TacticalIntentKind.Hold }
            });
            WriteSeatCmd(session, "beta", 2, new HamrStepCommand
            {
                DurationS = 0.1,
                Mode = HamrMode.Intent,
                Intent = new HamrIntentDto { Kind = TacticalIntentKind.Hold }
            });
            PumpStep(session, host, simDt: 1.0 / 60.0);

            host.AdvanceTicks.Should().Be(15 + 6);
            ReadSeatState(session, "alpha", 2).WindowEndReason.Should().Be(HamrWindowEndReason.PeerWindowEnded);
            ReadSeatState(session, "beta", 2).WindowEndReason.Should().Be(HamrWindowEndReason.DurationElapsed);
        }

        [Test]
        public void InactiveSeat_SuppressesStalePolicyTelemetry_WhileActiveQuittingStepPreservesIt()
        {
            const string policySource = """
                policy "patrol":
                    if self.health > 0.0:
                        hold()
                    else:
                        hold()
                """;

            // Part A: HoldOnce timeout on step 2 suppresses stale step-1 PolicyTelemetry, then step 3 resumes fresh telemetry.
            string holdDir = Path.Combine(_tempDir, "stale_hold");
            var holdHost = CreateTwoSeatHost();
            var holdSession = new HamrSession(
                holdHost,
                new HamrSessionOptions(holdDir)
                {
                    DefaultCaptureMode = HamrCaptureMode.None,
                    EnableVideoEncoding = false,
                    SeatCommandTimeoutSec = 1.0,
                    SeatTimeoutPolicy = HamrSeatTimeoutPolicy.HoldOnce
                },
                EinherjarRegistry.Default,
                new FfmpegFrameRecorder(probeOnInit: false));
            holdSession.BeginSession();

            WriteSeatCmd(holdSession, "alpha", 1, new HamrStepCommand { DurationS = 0.1, Mode = HamrMode.Policy, PolicySource = policySource });
            WriteSeatCmd(holdSession, "beta", 1, new HamrStepCommand { DurationS = 0.1, Mode = HamrMode.Policy, PolicySource = policySource });
            PumpStep(holdSession, holdHost, simDt: 1.0 / 60.0);

            HamrStepState betaHold1 = ReadSeatState(holdSession, "beta", 1);
            betaHold1.PolicyTelemetry.Should().NotBeNull();
            betaHold1.PolicyTelemetry!.TicksEvaluated.Should().Be(6);

            // Step 2: alpha submits, beta times out (TimedOutHold -> zero policy ticks executed).
            WriteSeatCmd(holdSession, "alpha", 2, new HamrStepCommand { DurationS = 0.2, Mode = HamrMode.Policy });
            holdSession.StepProcessFrame(1.1);
            holdSession.Phase.Should().Be(HamrSessionPhase.RunningWindow);
            PumpStep(holdSession, holdHost, simDt: 1.0 / 60.0);

            HamrStepState betaHold2 = ReadSeatState(holdSession, "beta", 2);
            betaHold2.SeatStatus.Should().Be(HamrSeatStatus.TimedOutHold);
            betaHold2.PolicyTelemetry.Should().BeNull();

            // Step 3: beta recovers and submits Mode=Policy -> fresh telemetry emitted.
            WriteSeatCmd(holdSession, "alpha", 3, new HamrStepCommand { DurationS = 0.1, Mode = HamrMode.Policy });
            WriteSeatCmd(holdSession, "beta", 3, new HamrStepCommand { DurationS = 0.1, Mode = HamrMode.Policy });
            PumpStep(holdSession, holdHost, simDt: 1.0 / 60.0);

            HamrStepState betaHold3 = ReadSeatState(holdSession, "beta", 3);
            betaHold3.SeatStatus.Should().Be(HamrSeatStatus.Active);
            betaHold3.PolicyTelemetry.Should().NotBeNull();
            betaHold3.PolicyTelemetry!.TicksEvaluated.Should().Be(6);

            // Part B: Forfeited seat suppresses stale PolicyTelemetry.
            string forfeitDir = Path.Combine(_tempDir, "stale_forfeit");
            var forfeitHost = CreateTwoSeatHost();
            var forfeitSession = new HamrSession(
                forfeitHost,
                new HamrSessionOptions(forfeitDir)
                {
                    DefaultCaptureMode = HamrCaptureMode.None,
                    EnableVideoEncoding = false,
                    SeatCommandTimeoutSec = 1.0,
                    SeatTimeoutPolicy = HamrSeatTimeoutPolicy.Forfeit
                },
                EinherjarRegistry.Default,
                new FfmpegFrameRecorder(probeOnInit: false));
            forfeitSession.BeginSession();

            WriteSeatCmd(forfeitSession, "alpha", 1, new HamrStepCommand { DurationS = 0.1, Mode = HamrMode.Policy, PolicySource = policySource });
            WriteSeatCmd(forfeitSession, "beta", 1, new HamrStepCommand { DurationS = 0.1, Mode = HamrMode.Policy, PolicySource = policySource });
            PumpStep(forfeitSession, forfeitHost, simDt: 1.0 / 60.0);
            ReadSeatState(forfeitSession, "beta", 1).PolicyTelemetry!.TicksEvaluated.Should().Be(6);

            WriteSeatCmd(forfeitSession, "alpha", 2, new HamrStepCommand { DurationS = 0.1, Mode = HamrMode.Policy });
            forfeitSession.StepProcessFrame(1.1);
            PumpStep(forfeitSession, forfeitHost, simDt: 1.0 / 60.0);

            HamrStepState betaForfeit2 = ReadSeatState(forfeitSession, "beta", 2);
            betaForfeit2.SeatStatus.Should().Be(HamrSeatStatus.Forfeited);
            betaForfeit2.PolicyTelemetry.Should().BeNull();

            // Part C: Quit seat preserves PolicyTelemetry on its active quitting step, then suppresses it on subsequent steps.
            string quitDir = Path.Combine(_tempDir, "stale_quit");
            var quitHost = CreateTwoSeatHost();
            var quitSession = new HamrSession(
                quitHost,
                new HamrSessionOptions(quitDir)
                {
                    DefaultCaptureMode = HamrCaptureMode.None,
                    EnableVideoEncoding = false,
                    SeatQuitPolicy = HamrSeatQuitPolicy.SeatDisconnect
                },
                EinherjarRegistry.Default,
                new FfmpegFrameRecorder(probeOnInit: false));
            quitSession.BeginSession();

            WriteSeatCmd(quitSession, "alpha", 1, new HamrStepCommand { DurationS = 0.1, Mode = HamrMode.Intent, Intent = new HamrIntentDto { Kind = TacticalIntentKind.Hold } });
            WriteSeatCmd(quitSession, "beta", 1, new HamrStepCommand { DurationS = 0.1, Mode = HamrMode.Policy, PolicySource = policySource, Quit = true });
            PumpStep(quitSession, quitHost, simDt: 1.0 / 60.0);

            HamrStepState betaQuit1 = ReadSeatState(quitSession, "beta", 1);
            betaQuit1.SeatStatus.Should().Be(HamrSeatStatus.Quit);
            betaQuit1.PolicyTelemetry.Should().NotBeNull();
            betaQuit1.PolicyTelemetry!.TicksEvaluated.Should().Be(6);

            WriteSeatCmd(quitSession, "alpha", 2, new HamrStepCommand { DurationS = 0.1, Mode = HamrMode.Intent, Intent = new HamrIntentDto { Kind = TacticalIntentKind.Hold } });
            PumpStep(quitSession, quitHost, simDt: 1.0 / 60.0);

            File.Exists(Path.Combine(quitSession.GetSeatDir("beta"), "state_0002.json")).Should().BeFalse();
            quitSession.GetSeatNextStepIndex("beta").Should().Be(2);
        }

        [Test]
        public void InactiveSeat_NeverForcesFlushRenderSettleOrCapture_WhenActiveSeatsRequestNone()
        {
            // Part A: Quit seat under DefaultCaptureMode=FrameOnly + WindowEndSettleFrames=3.
            string quitDir = Path.Combine(_tempDir, "cap_quit");
            var quitHost = CreateTwoSeatHost();
            var quitSession = new HamrSession(
                quitHost,
                new HamrSessionOptions(quitDir)
                {
                    DefaultCaptureMode = HamrCaptureMode.FrameOnly,
                    WindowEndSettleFrames = 3,
                    EnableVideoEncoding = false,
                    SeatQuitPolicy = HamrSeatQuitPolicy.SeatDisconnect
                },
                EinherjarRegistry.Default,
                new FfmpegFrameRecorder(probeOnInit: false));
            quitSession.BeginSession();

            WriteSeatCmd(quitSession, "alpha", 1, new HamrStepCommand { DurationS = 0.05, CaptureMode = HamrCaptureMode.None, Mode = HamrMode.Intent, Intent = new HamrIntentDto { Kind = TacticalIntentKind.Hold } });
            WriteSeatCmd(quitSession, "beta", 1, new HamrStepCommand { DurationS = 0.05, CaptureMode = HamrCaptureMode.None, Quit = true });
            PumpStep(quitSession, quitHost, simDt: 1.0 / 60.0);

            quitHost.FlushRenderCount = 0;
            quitHost.SeatList[0].CaptureFrameCount = 0;
            quitHost.SeatList[1].CaptureFrameCount = 0;

            WriteSeatCmd(quitSession, "alpha", 2, new HamrStepCommand { DurationS = 0.1, CaptureMode = HamrCaptureMode.None, Mode = HamrMode.Intent, Intent = new HamrIntentDto { Kind = TacticalIntentKind.Hold } });
            bool enteredSettleQuit = PumpStepTrackSettle(quitSession, simDt: 1.0 / 60.0);

            enteredSettleQuit.Should().BeFalse();
            quitHost.FlushRenderCount.Should().Be(0);
            quitHost.SeatList[0].CaptureFrameCount.Should().Be(0);
            quitHost.SeatList[1].CaptureFrameCount.Should().Be(0);
            File.Exists(Path.Combine(quitSession.GetSeatDir("beta"), "state_0002.json")).Should().BeFalse();
            quitSession.GetSeatNextStepIndex("beta").Should().Be(2);

            // Part B: TimedOutHold seat under DefaultCaptureMode=VideoAndFrame + WindowEndSettleFrames=3.
            string holdDir = Path.Combine(_tempDir, "cap_hold");
            var holdHost = CreateTwoSeatHost();
            var holdSession = new HamrSession(
                holdHost,
                new HamrSessionOptions(holdDir)
                {
                    DefaultCaptureMode = HamrCaptureMode.VideoAndFrame,
                    WindowEndSettleFrames = 3,
                    EnableVideoEncoding = false,
                    SeatCommandTimeoutSec = 1.0,
                    SeatTimeoutPolicy = HamrSeatTimeoutPolicy.HoldOnce
                },
                EinherjarRegistry.Default,
                new FfmpegFrameRecorder(probeOnInit: false));
            holdSession.BeginSession();
            while (holdSession.Phase != HamrSessionPhase.IdleWaitingForCommand)
            {
                holdSession.StepProcessFrame(1.0 / 60.0);
            }

            holdHost.FlushRenderCount = 0;
            holdHost.SeatList[0].CaptureFrameCount = 0;
            holdHost.SeatList[1].CaptureFrameCount = 0;

            WriteSeatCmd(holdSession, "alpha", 1, new HamrStepCommand { DurationS = 0.1, CaptureMode = HamrCaptureMode.None, Mode = HamrMode.Intent, Intent = new HamrIntentDto { Kind = TacticalIntentKind.Hold } });
            holdSession.StepProcessFrame(1.1);
            bool enteredSettleHold = PumpStepTrackSettle(holdSession, simDt: 1.0 / 60.0);

            enteredSettleHold.Should().BeFalse();
            holdHost.FlushRenderCount.Should().Be(0);
            holdHost.SeatList[0].CaptureFrameCount.Should().Be(0);
            holdHost.SeatList[1].CaptureFrameCount.Should().Be(0);

            // Part C: Forfeited seat under DefaultCaptureMode=FrameOnly + WindowEndSettleFrames=3.
            string forfeitDir = Path.Combine(_tempDir, "cap_forfeit");
            var forfeitHost = CreateTwoSeatHost();
            var forfeitSession = new HamrSession(
                forfeitHost,
                new HamrSessionOptions(forfeitDir)
                {
                    DefaultCaptureMode = HamrCaptureMode.FrameOnly,
                    WindowEndSettleFrames = 3,
                    EnableVideoEncoding = false,
                    SeatCommandTimeoutSec = 1.0,
                    SeatTimeoutPolicy = HamrSeatTimeoutPolicy.Forfeit
                },
                EinherjarRegistry.Default,
                new FfmpegFrameRecorder(probeOnInit: false));
            forfeitSession.BeginSession();
            while (forfeitSession.Phase != HamrSessionPhase.IdleWaitingForCommand)
            {
                forfeitSession.StepProcessFrame(1.0 / 60.0);
            }

            forfeitHost.FlushRenderCount = 0;
            forfeitHost.SeatList[0].CaptureFrameCount = 0;
            forfeitHost.SeatList[1].CaptureFrameCount = 0;

            WriteSeatCmd(forfeitSession, "alpha", 1, new HamrStepCommand { DurationS = 0.1, CaptureMode = HamrCaptureMode.None, Mode = HamrMode.Intent, Intent = new HamrIntentDto { Kind = TacticalIntentKind.Hold } });
            forfeitSession.StepProcessFrame(1.1);
            bool enteredSettleForfeit1 = PumpStepTrackSettle(forfeitSession, simDt: 1.0 / 60.0);

            enteredSettleForfeit1.Should().BeFalse();
            forfeitHost.FlushRenderCount.Should().Be(0);
            forfeitHost.SeatList[0].CaptureFrameCount.Should().Be(0);
            forfeitHost.SeatList[1].CaptureFrameCount.Should().Be(0);

            // Step 2: alpha continues solo with CaptureMode=None while beta remains Forfeited.
            WriteSeatCmd(forfeitSession, "alpha", 2, new HamrStepCommand { DurationS = 0.1, CaptureMode = HamrCaptureMode.None, Mode = HamrMode.Intent, Intent = new HamrIntentDto { Kind = TacticalIntentKind.Hold } });
            bool enteredSettleForfeit2 = PumpStepTrackSettle(forfeitSession, simDt: 1.0 / 60.0);

            enteredSettleForfeit2.Should().BeFalse();
            forfeitHost.FlushRenderCount.Should().Be(0);
            forfeitHost.SeatList[0].CaptureFrameCount.Should().Be(0);
            forfeitHost.SeatList[1].CaptureFrameCount.Should().Be(0);
        }

        [Test]
        public void MultiSeat_DevOpReset_PropagatesAcrossAllSeats_ForBothPolicyAndBrain()
        {
            var registry = new EinherjarRegistry();
            CountingBrain? createdBrain = null;
            BrainKey brainKey = default;
            brainKey = registry.Register(
                () =>
                {
                    createdBrain = new CountingBrain(brainKey);
                    return createdBrain;
                },
                EinherjarBrainArchitecture.Custom,
                "counting",
                "Counts Reset() calls for test verification.");

            const string policySource = """
                policy "steady":
                    if self.health > 0.0:
                        hold()
                    else:
                        hold()
                """;

            var host = CreateTwoSeatHost();
            var session = new HamrSession(
                host,
                new HamrSessionOptions(_tempDir)
                {
                    DefaultCaptureMode = HamrCaptureMode.None,
                    EnableVideoEncoding = false,
                    PrivilegedSeatIds = { "alpha", "beta" }
                },
                registry,
                new FfmpegFrameRecorder(probeOnInit: false));
            session.BeginSession();

            // Step 1: alpha runs Brain("counting"), beta runs Policy("steady") for 6 ticks.
            WriteSeatCmd(session, "alpha", 1, new HamrStepCommand { DurationS = 0.1, Mode = HamrMode.Brain, BrainId = "counting" });
            WriteSeatCmd(session, "beta", 1, new HamrStepCommand { DurationS = 0.1, Mode = HamrMode.Policy, PolicySource = policySource });
            PumpStep(session, host, simDt: 1.0 / 60.0);

            createdBrain.Should().NotBeNull();
            createdBrain!.ResetCount.Should().Be(1);
            ReadSeatState(session, "beta", 1).PolicyTelemetry!.TotalTicksEvaluated.Should().Be(6);

            // Step 2: ONLY alpha submits DevOp.Reset = true -> must reset BOTH alpha's Brain and beta's Policy.
            WriteSeatCmd(session, "alpha", 2, new HamrStepCommand
            {
                DurationS = 0.1,
                Mode = HamrMode.Brain,
                DevOps = new List<HamrDevOp> { new HamrDevOp { Reset = true } }
            });
            WriteSeatCmd(session, "beta", 2, new HamrStepCommand { DurationS = 0.1, Mode = HamrMode.Policy });
            PumpStep(session, host, simDt: 1.0 / 60.0);

            createdBrain.ResetCount.Should().Be(2);
            // If Reset did NOT propagate to beta, TotalTicksEvaluated would be 12 instead of 6.
            ReadSeatState(session, "beta", 2).PolicyTelemetry!.TotalTicksEvaluated.Should().Be(6);

            // Step 3: ONLY beta submits DevOp.Reset = true -> must propagate Reset back to alpha's Brain as well.
            WriteSeatCmd(session, "alpha", 3, new HamrStepCommand { DurationS = 0.1, Mode = HamrMode.Brain });
            WriteSeatCmd(session, "beta", 3, new HamrStepCommand
            {
                DurationS = 0.1,
                Mode = HamrMode.Policy,
                DevOps = new List<HamrDevOp> { new HamrDevOp { Reset = true } }
            });
            PumpStep(session, host, simDt: 1.0 / 60.0);

            createdBrain.ResetCount.Should().Be(3);
            ReadSeatState(session, "beta", 3).PolicyTelemetry!.TotalTicksEvaluated.Should().Be(6);
        }

        private static (List<string> Trace, HamrStepState AlphaState, HamrStepState BetaState) RunArrivalOrderScenario(
            string dir,
            bool writeBetaFirst)
        {
            var host = CreateTwoSeatHost();
            host.SeatList[0].ActorImpl.PostStepFeedback = new EinheriExecutionFeedback(TacticalIntentKind.MoveTo, EinheriIntentStatus.InProgress);
            host.SeatList[1].ActorImpl.PostStepFeedback = EinheriExecutionFeedback.Completed(TacticalIntentKind.MoveTo, 0UL);

            host.SeatList[0].ActorImpl.VisibleContactHandle = 1001UL;
            host.SeatList[1].ActorImpl.VisibleContactHandle = 2002UL;
            host.SeatList[0].RichImpl.SelfName = "AlphaShip";
            host.SeatList[0].RichImpl.ContactNames[1001UL] = "AlphaContact";
            host.SeatList[1].RichImpl.SelfName = "BetaShip";
            host.SeatList[1].RichImpl.ContactNames[2002UL] = "BetaContact";

            var options = new HamrSessionOptions(dir)
            {
                DefaultCaptureMode = HamrCaptureMode.None,
                EnableVideoEncoding = false
            };
            var session = new HamrSession(host, options, EinherjarRegistry.Default, new FfmpegFrameRecorder(probeOnInit: false));
            session.IsMultiSeat.Should().BeTrue();
            session.SeatIds.Should().Equal("alpha", "beta");
            session.BeginSession();

            host.SeatList[0].PendingCollisions.Add(new HamrCollisionEvent { Kind = "AlphaRock" });
            host.SeatList[0].PendingEvents.Add("alpha-only-event");
            host.SeatList[1].PendingCollisions.Add(new HamrCollisionEvent { Kind = "BetaRock" });
            host.SeatList[1].PendingEvents.Add("beta-only-event");

            var alphaCmd = new HamrStepCommand
            {
                DurationS = 0.25,
                Mode = HamrMode.Intent,
                Intent = new HamrIntentDto { Kind = TacticalIntentKind.MoveTo, Position = new[] { 15f, 0f, 0f } }
            };
            var betaCmd = new HamrStepCommand
            {
                DurationS = 0.25,
                Mode = HamrMode.Intent,
                Intent = new HamrIntentDto { Kind = TacticalIntentKind.MoveTo, Position = new[] { -15f, 0f, 0f } }
            };

            if (writeBetaFirst)
            {
                WriteSeatCmd(session, "beta", 1, betaCmd);
                session.StepProcessFrame(1.0 / 60.0);
                session.Phase.Should().Be(HamrSessionPhase.IdleWaitingForCommand);
                WriteSeatCmd(session, "alpha", 1, alphaCmd);
            }
            else
            {
                WriteSeatCmd(session, "alpha", 1, alphaCmd);
                session.StepProcessFrame(1.0 / 60.0);
                session.Phase.Should().Be(HamrSessionPhase.IdleWaitingForCommand);
                WriteSeatCmd(session, "beta", 1, betaCmd);
            }

            PumpStep(session, host, simDt: 1.0 / 60.0);
            return (new List<string>(host.Trace), ReadSeatState(session, "alpha", 1), ReadSeatState(session, "beta", 1));
        }

        [Test]
        public void MultiSeat_CadenceSkip_Strategic60sHold_WithTactical3sSubWindows_AndExactAccumulatorDigest()
        {
            // Variant A: auto_hold_until_s = 60.0 with VideoAndFrame capture pacing across 20x 3.0s sub-windows at 30Hz (1800 ticks).
            RunStrategic60sHoldScenario(Path.Combine(_tempDir, "until_60"), useAbsoluteUntil: true);
            // Variant B: relative auto_hold = true, duration_s = 60.0.
            RunStrategic60sHoldScenario(Path.Combine(_tempDir, "rel_60"), useAbsoluteUntil: false);
        }

        private static void RunStrategic60sHoldScenario(string dir, bool useAbsoluteUntil)
        {
            var strategic = new FakeHamrSeat("strategic", actorId: 1u, teamId: 1u);
            var tac1 = new FakeHamrSeat("tac1", actorId: 2u, teamId: 1u);
            var tac2 = new FakeHamrSeat("tac2", actorId: 3u, teamId: 2u);
            var host = new FakeMultiSeatHost(new[] { strategic, tac1, tac2 });
            var options = new HamrSessionOptions(dir)
            {
                DefaultCaptureMode = HamrCaptureMode.None,
                EnableVideoEncoding = true,
                WindowEndSettleFrames = 0
            };
            var session = new HamrSession(host, options, EinherjarRegistry.Default, new FfmpegFrameRecorder(probeOnInit: false));
            session.BeginSession();

            var stratCmd = new HamrStepCommand
            {
                Mode = HamrMode.Intent,
                Intent = new HamrIntentDto { Kind = TacticalIntentKind.MoveTo, Position = new[] { 500f, 0f, 0f } },
                CaptureMode = HamrCaptureMode.VideoAndFrame,
                CaptureFps = 1.0 // 1 frame per simulated second -> continuous across all 20 sub-windows
            };
            if (useAbsoluteUntil)
            {
                stratCmd.AutoHoldUntilS = 60.0;
            }
            else
            {
                stratCmd.AutoHold = true;
                stratCmd.DurationS = 60.0;
            }
            WriteSeatCmd(session, "strategic", 1, stratCmd);

            const double simDt = 1.0 / 30.0;
            for (int sub = 1; sub <= 20; sub++)
            {
                WriteSeatCmd(session, "tac1", sub, new HamrStepCommand
                {
                    DurationS = 3.0,
                    Mode = HamrMode.Intent,
                    Intent = new HamrIntentDto { Kind = TacticalIntentKind.Hold },
                    CaptureMode = HamrCaptureMode.None
                });
                WriteSeatCmd(session, "tac2", sub, new HamrStepCommand
                {
                    DurationS = 3.0,
                    Mode = HamrMode.Intent,
                    Intent = new HamrIntentDto { Kind = TacticalIntentKind.Hold },
                    CaptureMode = HamrCaptureMode.None
                });

                PumpStep(session, host, simDt);

                HamrStepState tac1State = ReadSeatState(session, "tac1", sub);
                HamrStepState tac2State = ReadSeatState(session, "tac2", sub);
                tac1State.Step.Should().Be(sub);
                tac2State.Step.Should().Be(sub);
                tac1State.WindowEndReason.Should().Be(HamrWindowEndReason.DurationElapsed);
                tac2State.WindowEndReason.Should().Be(HamrWindowEndReason.DurationElapsed);

                if (sub < 20)
                {
                    session.IsSeatHolding("strategic").Should().BeTrue();
                    session.GetSeatNextStepIndex("strategic").Should().Be(1);
                    File.Exists(Path.Combine(session.GetSeatDir("strategic"), "state_0001.json")).Should().BeFalse();
                    Directory.Exists(Path.Combine(session.GetSeatDir("strategic"), "frames_0001")).Should().BeTrue();
                }
            }

            session.IsSeatHolding("strategic").Should().BeFalse();
            session.GetSeatNextStepIndex("strategic").Should().Be(2);
            session.GetSeatNextStepIndex("tac1").Should().Be(21);
            session.GetSeatNextStepIndex("tac2").Should().Be(21);
            session.NextStepIndex.Should().Be(21);

            HamrStepState stratState = ReadSeatState(session, "strategic", 1);
            stratState.Step.Should().Be(1);
            stratState.WindowEndReason.Should().Be(HamrWindowEndReason.DurationElapsed);
            stratState.AlertTriggered.Should().BeNull();
            stratState.WindowDigest.Should().NotBeNull();
            stratState.WindowDigest!.Ticks.Should().Be(1800);
            stratState.WindowDigest.SimDurationS.Should().BeApproximately(60.0, 0.05);
            stratState.WindowDigest.PathDistanceM.Should().BeGreaterThan(250f);
            stratState.LastFramePath.Should().NotBeNullOrEmpty();

            // Blocker 5c: continuous capture pacing across sub-windows (60s at 1fps = ~60 sequence frames + 1 final frame),
            // and KeepFramePngs == false cleans up frames_0001/ after finalization even when mux fails / ffmpeg is absent.
            string framesDir = Path.Combine(session.GetSeatDir("strategic"), "frames_0001");
            Directory.Exists(framesDir).Should().BeFalse();
            strategic.CaptureFrameCount.Should().BeGreaterThanOrEqualTo(60);
        }

        [Test]
        public void MultiSeat_CadenceSkip_MidHoldHostAlert_WakesImmediately_WithFogOfWarOpacity()
        {
            var strategic = new FakeAlertHamrSeat("strategic", actorId: 1u, teamId: 1u);
            var tactical = new FakeHamrSeat("tactical", actorId: 2u, teamId: 2u);
            var host = new FakeMultiSeatHost(new[] { strategic, tactical });
            var session = new HamrSession(
                host,
                new HamrSessionOptions(_tempDir) { DefaultCaptureMode = HamrCaptureMode.None, EnableVideoEncoding = false },
                EinherjarRegistry.Default,
                new FfmpegFrameRecorder(probeOnInit: false));
            session.BeginSession();

            // Raise padded alert on tick 35 (mid sub-window 2) and whitespace alert on tick 50.
            strategic.ActorImpl.OnTick = (tick, _) =>
            {
                if (tick == 35)
                {
                    strategic.PendingAlert = "  station_under_attack  ";
                }
                else if (tick == 50)
                {
                    strategic.PendingAlert = "   \t  ";
                }
            };

            WriteSeatCmd(session, "strategic", 1, new HamrStepCommand
            {
                AutoHoldUntilS = 10.0,
                Mode = HamrMode.Intent,
                Intent = new HamrIntentDto { Kind = TacticalIntentKind.Hold }
            });
            WriteSeatCmd(session, "tactical", 1, new HamrStepCommand { DurationS = 0.5, Mode = HamrMode.Intent });
            PumpStep(session, host, simDt: 1.0 / 60.0); // 30 ticks
            session.IsSeatHolding("strategic").Should().BeTrue();

            // Sub-window 2: alert fires at tick 35 -> strategic wakes with trimmed "station_under_attack", tactical sees opaque PeerWindowEnded.
            WriteSeatCmd(session, "tactical", 2, new HamrStepCommand { DurationS = 0.5, Mode = HamrMode.Intent });
            PumpStep(session, host, simDt: 1.0 / 60.0);

            session.IsSeatHolding("strategic").Should().BeFalse();
            session.GetSeatNextStepIndex("strategic").Should().Be(2);
            HamrStepState stratState1 = ReadSeatState(session, "strategic", 1);
            stratState1.WindowEndReason.Should().Be(HamrWindowEndReason.HostAlert);
            stratState1.AlertTriggered.Should().Be("station_under_attack");
            stratState1.WindowDigest!.Ticks.Should().Be(35);

            HamrStepState tacState2 = ReadSeatState(session, "tactical", 2);
            tacState2.WindowEndReason.Should().Be(HamrWindowEndReason.PeerWindowEnded);
            tacState2.AlertTriggered.Should().BeNull();
            string tacRaw = File.ReadAllText(Path.Combine(session.GetSeatDir("tactical"), "state_0002.json"));
            tacRaw.Should().NotContain("alert_triggered");
            tacRaw.Should().NotContain("station_under_attack");

            // Step 2 on strategic (cmd_0002.json): whitespace-only alert normalizes to "host_alert".
            WriteSeatCmd(session, "strategic", 2, new HamrStepCommand { DurationS = 1.0, Mode = HamrMode.Intent });
            WriteSeatCmd(session, "tactical", 3, new HamrStepCommand { DurationS = 1.0, Mode = HamrMode.Intent });
            PumpStep(session, host, simDt: 1.0 / 60.0);

            HamrStepState stratState2 = ReadSeatState(session, "strategic", 2);
            stratState2.WindowEndReason.Should().Be(HamrWindowEndReason.HostAlert);
            stratState2.AlertTriggered.Should().Be("host_alert");

            // Step 3 on strategic: non-HostAlert wake clears AlertTriggered to null.
            WriteSeatCmd(session, "strategic", 3, new HamrStepCommand { DurationS = 0.1, Mode = HamrMode.Intent });
            WriteSeatCmd(session, "tactical", 4, new HamrStepCommand { DurationS = 0.1, Mode = HamrMode.Intent });
            PumpStep(session, host, simDt: 1.0 / 60.0);

            HamrStepState stratState3 = ReadSeatState(session, "strategic", 3);
            stratState3.WindowEndReason.Should().Be(HamrWindowEndReason.DurationElapsed);
            stratState3.AlertTriggered.Should().BeNull();
        }

        [Test]
        public void MultiSeat_CadenceSkip_SameTickBranchInterruptAndHostAlert_ConsumesAlertWithoutPhantomNextTurnWake()
        {
            var alpha = new FakeAlertHamrSeat("alpha", actorId: 1u, teamId: 1u);
            var beta = new FakeHamrSeat("beta", actorId: 2u, teamId: 2u);
            var host = new FakeMultiSeatHost(new[] { alpha, beta });
            var session = new HamrSession(
                host,
                new HamrSessionOptions(_tempDir) { DefaultCaptureMode = HamrCaptureMode.None, EnableVideoEncoding = false },
                EinherjarRegistry.Default,
                new FfmpegFrameRecorder(probeOnInit: false));
            session.BeginSession();

            // On tick 4 (before tick 5 Observe), drop health below 0.5 so BranchInterrupt fires on tick 5,
            // AND raise a HostAlert on tick 5.
            alpha.ActorImpl.OnTick = (tick, _) =>
            {
                if (tick == 4)
                {
                    alpha.ActorImpl.Health = 0.2f;
                }
                if (tick == 5)
                {
                    alpha.PendingAlert = "  convoy_ambushed  ";
                }
            };

            var sameTickPolicy = new HamrPolicyDto
            {
                Name = "same_tick_test",
                Branches = new List<HamrPolicyBranchDto>
                {
                    new HamrPolicyBranchDto
                    {
                        Name = "low_hp_interrupt",
                        When = "self.health < 0.5",
                        Interrupt = true,
                        Action = new HamrPolicyActionDto { Kind = TacticalIntentKind.RetreatAndRepair }
                    },
                    new HamrPolicyBranchDto
                    {
                        Name = "fallback",
                        Action = new HamrPolicyActionDto { Kind = TacticalIntentKind.Hold }
                    }
                }
            };
            WriteSeatCmd(session, "alpha", 1, new HamrStepCommand
            {
                AutoHold = true,
                DurationS = 5.0,
                Mode = HamrMode.Policy,
                Policy = sameTickPolicy
            });
            WriteSeatCmd(session, "beta", 1, new HamrStepCommand { DurationS = 1.0, Mode = HamrMode.Intent });
            PumpStep(session, host, simDt: 1.0 / 60.0);

            HamrStepState alphaState1 = ReadSeatState(session, "alpha", 1);
            alphaState1.WindowEndReason.Should().Be(HamrWindowEndReason.BranchInterrupt);
            alphaState1.InterruptBranch.Should().NotBeNullOrEmpty();
            alphaState1.AlertTriggered.Should().BeNull();
            alphaState1.Events.Should().Contain("host_alert:convoy_ambushed");
            alpha.PendingAlert.Should().BeNull("alert must be consumed on the same tick");

            // Next window must NOT phantom-wake on tick 1.
            alpha.ActorImpl.Health = 1.0f;
            WriteSeatCmd(session, "alpha", 2, new HamrStepCommand { DurationS = 0.2, Mode = HamrMode.Intent });
            WriteSeatCmd(session, "beta", 2, new HamrStepCommand { DurationS = 0.2, Mode = HamrMode.Intent });
            PumpStep(session, host, simDt: 1.0 / 60.0);

            HamrStepState alphaState2 = ReadSeatState(session, "alpha", 2);
            alphaState2.WindowEndReason.Should().Be(HamrWindowEndReason.DurationElapsed);
            alphaState2.AlertTriggered.Should().BeNull();
            alphaState2.WindowDigest!.Ticks.Should().Be(12);
        }

        [Test]
        public void MultiSeat_CadenceSkip_MidHoldBreakWhenOnEdge_AndPolicyBranchInterrupt()
        {
            var alpha = new FakeHamrSeat("alpha", actorId: 1u, teamId: 1u);
            var beta = new FakeHamrSeat("beta", actorId: 2u, teamId: 2u);
            var host = new FakeMultiSeatHost(new[] { alpha, beta });
            var session = new HamrSession(
                host,
                new HamrSessionOptions(_tempDir) { DefaultCaptureMode = HamrCaptureMode.None, EnableVideoEncoding = false },
                EinherjarRegistry.Default,
                new FfmpegFrameRecorder(probeOnInit: false));
            session.BeginSession();

            // Blocker 5b pin: preBreakCtx samples against seat.WindowTargetDurationS (5.0), NOT peer windowDurationS (0.5).
            // Rule `window.remaining < 4.2` is FALSE at preObs (remaining=5.0), stays FALSE during sub-window 1 (remaining 5.0->4.5),
            // and triggers on rising edge during sub-window 2 when cumulative elapsed passes 0.8s (remaining < 4.2)!
            var holdPolicy = new HamrPolicyDto
            {
                Name = "hold_policy",
                Branches = new List<HamrPolicyBranchDto>
                {
                    new HamrPolicyBranchDto
                    {
                        Name = "fallback",
                        Action = new HamrPolicyActionDto { Kind = TacticalIntentKind.Hold }
                    }
                }
            };
            WriteSeatCmd(session, "alpha", 1, new HamrStepCommand
            {
                AutoHold = true,
                DurationS = 5.0,
                Mode = HamrMode.Policy,
                Policy = holdPolicy,
                BreakWhen = new List<HamrBreakRuleDto>
                {
                    new HamrBreakRuleDto
                    {
                        Name = "rem_edge",
                        When = "window.remaining < 4.2",
                        OnEdge = true
                    }
                }
            });
            WriteSeatCmd(session, "beta", 1, new HamrStepCommand { DurationS = 0.5, Mode = HamrMode.Intent });
            PumpStep(session, host, simDt: 1.0 / 60.0); // 30 ticks (0.5s elapsed, 4.5s remaining)
            session.IsSeatHolding("alpha").Should().BeTrue();

            // Sub-window 2: beta submits 0.5s; at ~0.8167s cumulative elapsed (tick 49), remaining drops below 4.2 -> rising edge fires!
            WriteSeatCmd(session, "beta", 2, new HamrStepCommand { DurationS = 0.5, Mode = HamrMode.Intent });
            PumpStep(session, host, simDt: 1.0 / 60.0);

            session.IsSeatHolding("alpha").Should().BeFalse();
            HamrStepState alphaState = ReadSeatState(session, "alpha", 1);
            alphaState.WindowEndReason.Should().Be(HamrWindowEndReason.BreakWhen);
            alphaState.BreakRuleTriggered.Should().Be("rem_edge");
            alphaState.WindowDigest!.Ticks.Should().BeGreaterThan(45);
            alphaState.PolicyTelemetry.Should().NotBeNull();
            alphaState.PolicyTelemetry!.TicksEvaluated.Should().Be((uint)alphaState.WindowDigest.Ticks);
        }

        [Test]
        public void MultiSeat_CadenceSkip_PreBreakCtxUsesOwnTargetDuration_NotShorterPeerDuration()
        {
            // Order the shorter peer (beta, 0.5s) BEFORE the holding seat (alpha, 5.0s) so minDurationS is already 0.5s
            // when alpha's preBreakCtx is constructed. Rule `window.remaining > 2.0` with on_edge=true is TRUE at
            // alpha's own target duration (5.0s) and FALSE at beta's shorter duration (0.5s). If preBreakCtx ever
            // regresses to peer windowDurationS (0.5f), PrevBreakTruth starts false and tick 1 (4.9833 > 2.0) false-fires.
            var beta = new FakeHamrSeat("beta", actorId: 2u, teamId: 2u);
            var alpha = new FakeHamrSeat("alpha", actorId: 1u, teamId: 1u);
            var host = new FakeMultiSeatHost(new[] { beta, alpha });
            var session = new HamrSession(
                host,
                new HamrSessionOptions(_tempDir) { DefaultCaptureMode = HamrCaptureMode.None, EnableVideoEncoding = false },
                EinherjarRegistry.Default,
                new FfmpegFrameRecorder(probeOnInit: false));
            session.BeginSession();

            WriteSeatCmd(session, "beta", 1, new HamrStepCommand { DurationS = 0.5, Mode = HamrMode.Intent });
            WriteSeatCmd(session, "alpha", 1, new HamrStepCommand
            {
                AutoHold = true,
                DurationS = 5.0,
                Mode = HamrMode.Intent,
                Intent = new HamrIntentDto { Kind = TacticalIntentKind.Hold },
                BreakWhen = new List<HamrBreakRuleDto>
                {
                    new HamrBreakRuleDto
                    {
                        Name = "rem_above_2",
                        When = "window.remaining > 2.0",
                        OnEdge = true
                    }
                }
            });

            PumpStep(session, host, simDt: 1.0 / 60.0);

            session.IsSeatHolding("alpha").Should().BeTrue("on_edge rule window.remaining > 2.0 must not false-fire on tick 1");
            HamrStepState betaState = ReadSeatState(session, "beta", 1);
            betaState.WindowEndReason.Should().Be(HamrWindowEndReason.DurationElapsed);
            betaState.WindowDigest!.Ticks.Should().Be(30);
        }

        [Test]
        public void MultiSeat_CadenceSkip_PeerCompileError_AndPeerZeroDuration_DoNotWakeHoldingSeat_AndForcedQuitPreservesState()
        {
            // Part A: non-quitting peer compile error and peer duration_s == 0 do NOT wake holding seat or wipe ExtraCameras;
            // forced wake on peer {quit:true} (duration_s=0) under TerminateSession preserves all state.
            RunForcedWakeQuitScenario(Path.Combine(_tempDir, "forced_zero_quit"), peerCompileErrorOnQuit: false);

            // Part B: forced wake on peer {policy_source:BAD, quit:true} under TerminateSession preserves all state.
            RunForcedWakeQuitScenario(Path.Combine(_tempDir, "forced_compile_err_quit"), peerCompileErrorOnQuit: true);
        }

        private static void RunForcedWakeQuitScenario(string dir, bool peerCompileErrorOnQuit)
        {
            var alpha = new FakeHamrSeat("alpha", actorId: 1u, teamId: 1u);
            var beta = new FakeHamrSeat("beta", actorId: 2u, teamId: 2u);
            var host = new FakeFullMultiSeatHost(new[] { alpha, beta });
            var options = new HamrSessionOptions(dir)
            {
                DefaultCaptureMode = HamrCaptureMode.None,
                EnableVideoEncoding = false,
                SeatQuitPolicy = HamrSeatQuitPolicy.TerminateSession,
                WindowEndSettleFrames = 0,
                PrivilegedSeatIds = { "alpha" }
            };
            var session = new HamrSession(host, options, EinherjarRegistry.Default, new FfmpegFrameRecorder(probeOnInit: false));
            session.BeginSession();

            var validPolicy = new HamrPolicyDto
            {
                Name = "strat_pol",
                Branches = new List<HamrPolicyBranchDto>
                {
                    new HamrPolicyBranchDto
                    {
                        Name = "advance",
                        Action = new HamrPolicyActionDto
                        {
                            Kind = TacticalIntentKind.MoveTo,
                            Position = new[] { 100f, 0f, 0f }
                        }
                    }
                }
            };
            WriteSeatCmd(session, "alpha", 1, new HamrStepCommand
            {
                AutoHold = true,
                DurationS = 10.0,
                Mode = HamrMode.Policy,
                Policy = validPolicy,
                CaptureMode = HamrCaptureMode.FrameOnly,
                Bookmark = "bm_alpha_hold",
                ExtraCameras = new List<HamrCameraRigDto> { new HamrCameraRigDto { Name = "overview" } }
            });
            WriteSeatCmd(session, "beta", 1, new HamrStepCommand { DurationS = 0.25, Mode = HamrMode.Intent });

            // Pump sub-window 1 with a brief wall-clock tick so AvgFps > 0.
            session.StepProcessFrame(1.0 / 60.0);
            Thread.Sleep(5);
            PumpStep(session, host, simDt: 1.0 / 60.0);
            session.IsSeatHolding("alpha").Should().BeTrue();

            // Peer sends non-quitting compile error -> alpha must stay holding and session.NextStepIndex must NOT advance!
            int stepIndexBeforeCompileErr = session.NextStepIndex;
            WriteSeatCmd(session, "beta", 2, new HamrStepCommand { PolicySource = "invalid syntax !!!", DurationS = 0.25 });
            session.StepProcessFrame(1.0 / 60.0);
            session.Phase.Should().Be(HamrSessionPhase.IdleWaitingForCommand);
            session.NextStepIndex.Should().Be(stepIndexBeforeCompileErr);
            session.GetSeatNextStepIndex("beta").Should().Be(3);
            session.IsSeatHolding("alpha").Should().BeTrue();
            ReadSeatState(session, "beta", 2).WindowEndReason.Should().Be(HamrWindowEndReason.PolicyCompileError);

            // Peer sends non-quitting duration_s == 0 -> alpha must stay holding!
            WriteSeatCmd(session, "beta", 3, new HamrStepCommand { DurationS = 0.0, Mode = HamrMode.Intent });
            PumpStep(session, host, simDt: 1.0 / 60.0);
            session.IsSeatHolding("alpha").Should().BeTrue();
            ReadSeatState(session, "beta", 3).WindowEndReason.Should().Be(HamrWindowEndReason.ZeroDuration);

            // Now peer forces session quit under TerminateSession.
            if (peerCompileErrorOnQuit)
            {
                WriteSeatCmd(session, "beta", 4, new HamrStepCommand
                {
                    PolicySource = "BAD SYNTAX @@@",
                    Quit = true
                });
            }
            else
            {
                WriteSeatCmd(session, "beta", 4, new HamrStepCommand
                {
                    DurationS = 0.0,
                    Quit = true
                });
            }
            PumpStep(session, host, simDt: 1.0 / 60.0);

            session.Phase.Should().Be(HamrSessionPhase.Done);
            host.QuitRequested.Should().BeTrue();
            host.RecordedBookmarks.Should().Contain("bm_alpha_hold");

            HamrStepState alphaState = ReadSeatState(session, "alpha", 1);
            alphaState.Step.Should().Be(1);
            alphaState.Quit.Should().BeTrue();
            alphaState.WindowEndReason.Should().Be(HamrWindowEndReason.PeerWindowEnded);
            alphaState.WindowDigest.Should().NotBeNull();
            alphaState.WindowDigest!.Ticks.Should().Be(15);
            alphaState.PolicyTelemetry.Should().NotBeNull();
            alphaState.PolicyTelemetry!.PolicyName.Should().Be("strat_pol");
            alphaState.PolicyTelemetry.TicksEvaluated.Should().Be(15u);
            alphaState.ActiveIntentKind.Should().Be(TacticalIntentKind.MoveTo);
            alphaState.AvgFps.Should().BeGreaterThan(0.0);
            alphaState.LastFramePath.Should().NotBeNullOrEmpty();
            alphaState.LastFramePath!.Should().EndWith("frame_0001.png");
            alphaState.ExtraCameraClips.Should().NotBeNull();
            alphaState.ExtraCameraClips!.Should().ContainSingle(c => c.Camera == "overview" && c.FramePath != null && c.FramePath.EndsWith("frame_0001.png"));
        }

        [Test]
        public void MultiSeat_CadenceSkip_ScenarioRewind_AndDevOpReset_MidHold_WipeStaleCaptureAndWakeWithPeerWindowEnded()
        {
            RunMidHoldResetScenario(Path.Combine(_tempDir, "scenario_3s"), resetKind: "scenario", peerDurationS: 0.25);
            RunMidHoldResetScenario(Path.Combine(_tempDir, "scenario_0s"), resetKind: "scenario", peerDurationS: 0.0);
            RunMidHoldResetScenario(Path.Combine(_tempDir, "rewind_3s"), resetKind: "rewind", peerDurationS: 0.25);
            RunMidHoldResetScenario(Path.Combine(_tempDir, "rewind_0s"), resetKind: "rewind", peerDurationS: 0.0);
            RunMidHoldResetScenario(Path.Combine(_tempDir, "devop_3s"), resetKind: "devop", peerDurationS: 0.25);
            RunMidHoldResetScenario(Path.Combine(_tempDir, "devop_0s"), resetKind: "devop", peerDurationS: 0.0);
        }

        private static void RunMidHoldResetScenario(string dir, string resetKind, double peerDurationS)
        {
            var alpha = new FakeHamrSeat("alpha", actorId: 1u, teamId: 1u);
            var beta = new FakeHamrSeat("beta", actorId: 2u, teamId: 2u);
            var host = new FakeFullMultiSeatHost(new[] { alpha, beta });
            var session = new HamrSession(
                host,
                new HamrSessionOptions(dir)
                {
                    DefaultCaptureMode = HamrCaptureMode.None,
                    EnableVideoEncoding = true,
                    WindowEndSettleFrames = 0,
                    PrivilegedSeatIds = { "beta" }
                },
                EinherjarRegistry.Default,
                new FfmpegFrameRecorder(probeOnInit: false));
            session.BeginSession();

            WriteSeatCmd(session, "alpha", 1, new HamrStepCommand
            {
                AutoHold = true,
                DurationS = 10.0,
                Mode = HamrMode.Intent,
                Intent = new HamrIntentDto { Kind = TacticalIntentKind.MoveTo, Position = new[] { 100f, 0f, 0f } },
                CaptureMode = HamrCaptureMode.VideoAndFrame,
                CaptureFps = 10.0
            });
            WriteSeatCmd(session, "beta", 1, new HamrStepCommand { DurationS = 0.25, Mode = HamrMode.Intent });
            PumpStep(session, host, simDt: 1.0 / 60.0);
            session.IsSeatHolding("alpha").Should().BeTrue();
            int preResetCaptures = alpha.CaptureFrameCount;
            preResetCaptures.Should().BeGreaterThan(0);

            var resetCmd = new HamrStepCommand { DurationS = peerDurationS, Mode = HamrMode.Intent };
            if (resetKind == "scenario")
            {
                resetCmd.ScenarioPath = "arena_reset.json";
            }
            else if (resetKind == "rewind")
            {
                resetCmd.Rewind = new HamrRewindRequestDto { Bookmark = "start" };
            }
            else
            {
                resetCmd.DevOps = new List<HamrDevOp> { new HamrDevOp { Reset = true } };
            }
            WriteSeatCmd(session, "beta", 2, resetCmd);
            PumpStep(session, host, simDt: 1.0 / 60.0);

            session.IsSeatHolding("alpha").Should().BeFalse();
            session.GetSeatNextStepIndex("alpha").Should().Be(2);
            HamrStepState alphaState = ReadSeatState(session, "alpha", 1);
            alphaState.WindowEndReason.Should().Be(HamrWindowEndReason.PeerWindowEnded);
            alphaState.LastFramePath.Should().BeNull("reset holding seat must have ActiveCaptureMode wiped to None");
            alphaState.ClipPath.Should().BeNull();
            alpha.CaptureFrameCount.Should().Be(preResetCaptures, "no spliced post-reset capture frames");

            if (peerDurationS <= 0.0)
            {
                alphaState.WindowDigest.Should().BeNull();
            }
            else
            {
                alphaState.WindowDigest.Should().NotBeNull();
                alphaState.WindowDigest!.Ticks.Should().Be(15, "pre-reset ticks must be wiped; only post-reset ticks recorded");
            }

            // Verify alpha can cleanly enter a new auto_hold on the next barrier (cmd_0002.json).
            WriteSeatCmd(session, "alpha", 2, new HamrStepCommand { AutoHold = true, DurationS = 5.0, Mode = HamrMode.Intent });
            WriteSeatCmd(session, "beta", 3, new HamrStepCommand { DurationS = 0.25, Mode = HamrMode.Intent });
            PumpStep(session, host, simDt: 1.0 / 60.0);
            session.IsSeatHolding("alpha").Should().BeTrue();
        }

        [Test]
        public void MultiSeat_CadenceSkip_DevOpResetMidHold_WipedPolicyAndRawSeatsHoldCleanly()
        {
            // Part A: Wiped holding Policy seat with `window.remaining < 1.0` interrupt branch must NOT tick
            // ActivePolicyBrain or fire BranchInterrupt during peer's post-reset window, must NOT abort peer's
            // post-reset window, and must wake cleanly as PeerWindowEnded with Hold intent and null PolicyTelemetry.
            {
                string dir = Path.Combine(_tempDir, "devop_reset_policy");
                var alpha = new FakeHamrSeat("alpha", actorId: 1u, teamId: 1u);
                var beta = new FakeHamrSeat("beta", actorId: 2u, teamId: 2u);
                var host = new FakeFullMultiSeatHost(new[] { alpha, beta });
                var session = new HamrSession(
                    host,
                    new HamrSessionOptions(dir)
                {
                    DefaultCaptureMode = HamrCaptureMode.None,
                    EnableVideoEncoding = false,
                    PrivilegedSeatIds = { "beta" }
                },
                    EinherjarRegistry.Default,
                    new FfmpegFrameRecorder(probeOnInit: false));
                session.BeginSession();

                var interruptPolicy = new HamrPolicyDto
                {
                    Name = "near_end_interrupt",
                    InterruptOnInitialTick = true,
                    Branches = new List<HamrPolicyBranchDto>
                    {
                        new HamrPolicyBranchDto
                        {
                            Name = "near_end",
                            When = "window.remaining < 1.0",
                            Interrupt = true,
                            Action = new HamrPolicyActionDto { Kind = TacticalIntentKind.RetreatAndRepair }
                        },
                        new HamrPolicyBranchDto
                        {
                            Name = "advance",
                            Action = new HamrPolicyActionDto
                            {
                                Kind = TacticalIntentKind.MoveTo,
                                Position = new[] { 100f, 0f, 0f }
                            }
                        }
                    }
                };

                WriteSeatCmd(session, "alpha", 1, new HamrStepCommand
                {
                    AutoHold = true,
                    DurationS = 5.0,
                    Mode = HamrMode.Policy,
                    Policy = interruptPolicy
                });
                WriteSeatCmd(session, "beta", 1, new HamrStepCommand { DurationS = 0.25, Mode = HamrMode.Intent });
                PumpStep(session, host, simDt: 1.0 / 60.0);
                session.IsSeatHolding("alpha").Should().BeTrue();
                alpha.ActorImpl.ExecutedIntentKinds.Clear();

                // Beta issues DevOp.Reset with a 1.0s post-reset window.
                WriteSeatCmd(session, "beta", 2, new HamrStepCommand
                {
                    DurationS = 1.0,
                    Mode = HamrMode.Intent,
                    DevOps = new List<HamrDevOp> { new HamrDevOp { Reset = true } }
                });
                PumpStep(session, host, simDt: 1.0 / 60.0);

                session.IsSeatHolding("alpha").Should().BeFalse();
                alpha.ActorImpl.ExecutedIntentKinds.Should().HaveCount(60);
                alpha.ActorImpl.ExecutedIntentKinds.Should().OnlyContain(k => k == TacticalIntentKind.Hold);

                HamrStepState alphaState = ReadSeatState(session, "alpha", 1);
                alphaState.WindowEndReason.Should().Be(HamrWindowEndReason.PeerWindowEnded);
                alphaState.InterruptBranch.Should().BeNull();
                alphaState.ActiveIntentKind.Should().Be(TacticalIntentKind.Hold);
                alphaState.PolicyTelemetry.Should().BeNull();
                alphaState.WindowDigest.Should().NotBeNull();
                alphaState.WindowDigest!.Ticks.Should().Be(60);
                alphaState.WindowDigest.BranchDwellS.Should().BeNullOrEmpty();

                HamrStepState betaState = ReadSeatState(session, "beta", 2);
                betaState.WindowEndReason.Should().Be(HamrWindowEndReason.DurationElapsed);
                betaState.WindowDigest!.Ticks.Should().Be(60);
            }

            // Part B: Wiped holding Raw seat (Throttle=1, Fire=true) must execute Hold instead of RawOverride
            // during peer's post-reset window.
            {
                string dir = Path.Combine(_tempDir, "devop_reset_raw");
                var alpha = new FakeHamrSeat("alpha", actorId: 1u, teamId: 1u);
                var beta = new FakeHamrSeat("beta", actorId: 2u, teamId: 2u);
                var host = new FakeFullMultiSeatHost(new[] { alpha, beta });
                var session = new HamrSession(
                    host,
                    new HamrSessionOptions(dir)
                {
                    DefaultCaptureMode = HamrCaptureMode.None,
                    EnableVideoEncoding = false,
                    PrivilegedSeatIds = { "beta" }
                },
                    EinherjarRegistry.Default,
                    new FfmpegFrameRecorder(probeOnInit: false));
                session.BeginSession();

                WriteSeatCmd(session, "alpha", 1, new HamrStepCommand
                {
                    AutoHold = true,
                    DurationS = 5.0,
                    Mode = HamrMode.Raw,
                    Raw = new HamrRawInputDto { Throttle = 1.0f, Fire = true }
                });
                WriteSeatCmd(session, "beta", 1, new HamrStepCommand { DurationS = 0.25, Mode = HamrMode.Intent });
                PumpStep(session, host, simDt: 1.0 / 60.0);
                session.IsSeatHolding("alpha").Should().BeTrue();
                alpha.ActorImpl.ExecutedIntentKinds.Should().OnlyContain(k => k == TacticalIntentKind.RawOverride);
                alpha.ActorImpl.ExecutedIntentKinds.Clear();

                WriteSeatCmd(session, "beta", 2, new HamrStepCommand
                {
                    DurationS = 0.25,
                    Mode = HamrMode.Intent,
                    DevOps = new List<HamrDevOp> { new HamrDevOp { Reset = true } }
                });
                PumpStep(session, host, simDt: 1.0 / 60.0);

                session.IsSeatHolding("alpha").Should().BeFalse();
                alpha.ActorImpl.ExecutedIntentKinds.Should().HaveCount(15);
                alpha.ActorImpl.ExecutedIntentKinds.Should().OnlyContain(k => k == TacticalIntentKind.Hold);

                HamrStepState alphaState = ReadSeatState(session, "alpha", 1);
                alphaState.WindowEndReason.Should().Be(HamrWindowEndReason.PeerWindowEnded);
                alphaState.ActiveIntentKind.Should().Be(TacticalIntentKind.Hold);
                alphaState.WindowDigest!.Ticks.Should().Be(15);

                HamrStepState betaState = ReadSeatState(session, "beta", 2);
                betaState.WindowEndReason.Should().Be(HamrWindowEndReason.DurationElapsed);
                betaState.WindowDigest!.Ticks.Should().Be(15);
            }
        }

        [Test]
        public void MultiSeat_CadenceSkip_Float32ElapsedTimeSec_AutoHoldUntilAtCurrentSimTime_ZeroTicks()
        {
            var alpha = new FakeHamrSeat("alpha", actorId: 1u, teamId: 1u);
            var beta = new FakeHamrSeat("beta", actorId: 2u, teamId: 2u);
            // Set fractional float32 timestamp t=17.3s where 17.3 - (double)(float)17.3 = +7.629e-7 > 0.
            alpha.ActorImpl.SetSimTime(1038u, 17.3);
            beta.ActorImpl.SetSimTime(1038u, 17.3);

            var host = new FakeMultiSeatHost(new[] { alpha, beta });
            var session = new HamrSession(
                host,
                new HamrSessionOptions(_tempDir) { DefaultCaptureMode = HamrCaptureMode.None, EnableVideoEncoding = false },
                EinherjarRegistry.Default,
                new FfmpegFrameRecorder(probeOnInit: false));
            session.BeginSession();

            WriteSeatCmd(session, "alpha", 1, new HamrStepCommand { AutoHoldUntilS = 17.3, Mode = HamrMode.Intent });
            WriteSeatCmd(session, "beta", 1, new HamrStepCommand { DurationS = 1.0, Mode = HamrMode.Intent });
            PumpStep(session, host, simDt: 1.0 / 60.0);

            host.AdvanceTicks.Should().Be(0, "rawDelta <= 1e-6 must snap to 0.0 and advance 0 simulation ticks");
            ReadSeatState(session, "alpha", 1).WindowEndReason.Should().Be(HamrWindowEndReason.ZeroDuration);
            ReadSeatState(session, "beta", 1).WindowEndReason.Should().Be(HamrWindowEndReason.PeerWindowEnded);
        }

        [Test]
        public void MultiSeat_CadenceSkip_Quit_Timeout_AndStaggeredMultiHold()
        {
            // 1. Timeout loop skips IsHoldingCadence seats under HoldOnce and Forfeit;
            //    Branch 2 non-Active wake WindowEndReason matches anyEarlyTrigger ? PeerWindowEnded : DurationElapsed.
            {
                var dir = Path.Combine(_tempDir, "timeout_holdonce");
                var alpha = new FakeHamrSeat("alpha", actorId: 1u, teamId: 1u);
                var beta = new FakeHamrSeat("beta", actorId: 2u, teamId: 2u);
                var host = new FakeMultiSeatHost(new[] { alpha, beta });
                var session = new HamrSession(
                    host,
                    new HamrSessionOptions(dir)
                    {
                        DefaultCaptureMode = HamrCaptureMode.None,
                        EnableVideoEncoding = false,
                        SeatCommandTimeoutSec = 0.5,
                        SeatTimeoutPolicy = HamrSeatTimeoutPolicy.HoldOnce
                    },
                    EinherjarRegistry.Default,
                    new FfmpegFrameRecorder(probeOnInit: false));
                session.BeginSession();

                // Alpha holds for 1.0s; beta runs 0.25s.
                WriteSeatCmd(session, "alpha", 1, new HamrStepCommand { AutoHold = true, DurationS = 1.0, Mode = HamrMode.Intent });
                WriteSeatCmd(session, "beta", 1, new HamrStepCommand { DurationS = 0.25, Mode = HamrMode.Intent });
                PumpStep(session, host, simDt: 1.0 / 60.0);
                session.IsSeatHolding("alpha").Should().BeTrue();

                // Beta misses barrier timeout (0.5s) -> beta gets TimedOutHold, alpha is NOT timed out and finishes remaining 0.75s!
                for (int f = 0; f < 40 && session.Phase == HamrSessionPhase.IdleWaitingForCommand; f++)
                {
                    session.StepProcessFrame(0.05);
                }
                session.Phase.Should().Be(HamrSessionPhase.RunningWindow);
                PumpStep(session, host, simDt: 1.0 / 60.0);

                host.StatusChanges.Should().NotContain(s => s.SeatId == "alpha");
                ReadSeatState(session, "alpha", 1).WindowEndReason.Should().Be(HamrWindowEndReason.DurationElapsed);
                HamrStepState betaTimeoutState = ReadSeatState(session, "beta", 2);
                betaTimeoutState.SeatStatus.Should().Be(HamrSeatStatus.TimedOutHold);
                betaTimeoutState.WindowEndReason.Should().Be(HamrWindowEndReason.DurationElapsed);
            }

            // 2. Forfeit timeout skips IsHoldingCadence seat, forfeits missing peer, and auto-releases solo hold;
            //    non-Active forfeited seat gets PeerWindowEnded when holding seat wakes on HostAlert (Branch 2).
            {
                var dir = Path.Combine(_tempDir, "timeout_forfeit_branch2");
                var alpha = new FakeAlertHamrSeat("alpha", actorId: 1u, teamId: 1u);
                var beta = new FakeHamrSeat("beta", actorId: 2u, teamId: 2u);
                var host = new FakeMultiSeatHost(new[] { alpha, beta });
                var session = new HamrSession(
                    host,
                    new HamrSessionOptions(dir)
                    {
                        DefaultCaptureMode = HamrCaptureMode.None,
                        EnableVideoEncoding = false,
                        SeatCommandTimeoutSec = 0.5,
                        SeatTimeoutPolicy = HamrSeatTimeoutPolicy.Forfeit
                    },
                    EinherjarRegistry.Default,
                    new FfmpegFrameRecorder(probeOnInit: false));
                session.BeginSession();

                alpha.ActorImpl.OnTick = (tick, _) =>
                {
                    if (tick == 20)
                    {
                        alpha.PendingAlert = "solo_alert";
                    }
                };

                WriteSeatCmd(session, "alpha", 1, new HamrStepCommand { AutoHold = true, DurationS = 1.0, Mode = HamrMode.Intent });
                WriteSeatCmd(session, "beta", 1, new HamrStepCommand { DurationS = 0.25, Mode = HamrMode.Intent });
                PumpStep(session, host, simDt: 1.0 / 60.0); // 15 ticks
                session.IsSeatHolding("alpha").Should().BeTrue();

                // Beta misses timeout -> beta forfeited, alpha continues solo and wakes on tick 20 alert.
                for (int f = 0; f < 40 && session.Phase == HamrSessionPhase.IdleWaitingForCommand; f++)
                {
                    session.StepProcessFrame(0.05);
                }
                PumpStep(session, host, simDt: 1.0 / 60.0);

                host.StatusChanges.Should().Contain(("beta", HamrSeatStatus.Forfeited));
                host.StatusChanges.Should().NotContain(s => s.SeatId == "alpha");
                ReadSeatState(session, "alpha", 1).WindowEndReason.Should().Be(HamrWindowEndReason.HostAlert);
                HamrStepState beta2 = ReadSeatState(session, "beta", 2);
                beta2.SeatStatus.Should().Be(HamrSeatStatus.Forfeited);
                beta2.WindowEndReason.Should().Be(HamrWindowEndReason.ZeroDuration);
            }

            // 3. SeatDisconnect auto-releases solo hold.
            {
                var dir = Path.Combine(_tempDir, "seat_disconnect_solo");
                var alpha = new FakeHamrSeat("alpha", actorId: 1u, teamId: 1u);
                var beta = new FakeHamrSeat("beta", actorId: 2u, teamId: 2u);
                var host = new FakeMultiSeatHost(new[] { alpha, beta });
                var session = new HamrSession(
                    host,
                    new HamrSessionOptions(dir)
                    {
                        DefaultCaptureMode = HamrCaptureMode.None,
                        EnableVideoEncoding = false,
                        SeatQuitPolicy = HamrSeatQuitPolicy.SeatDisconnect
                    },
                    EinherjarRegistry.Default,
                    new FfmpegFrameRecorder(probeOnInit: false));
                session.BeginSession();

                WriteSeatCmd(session, "alpha", 1, new HamrStepCommand { AutoHold = true, DurationS = 0.5, Mode = HamrMode.Intent });
                WriteSeatCmd(session, "beta", 1, new HamrStepCommand { DurationS = 0.25, Quit = true, Mode = HamrMode.Intent });
                PumpStep(session, host, simDt: 1.0 / 60.0); // 15 ticks; beta quits, alpha auto-releases into solo sub-window 2
                session.IsSeatHolding("alpha").Should().BeTrue();
                session.Phase.Should().Be(HamrSessionPhase.RunningWindow);

                // Finish solo sub-window 2 without any additional commands!
                PumpStep(session, host, simDt: 1.0 / 60.0);
                session.IsSeatHolding("alpha").Should().BeFalse();
                HamrStepState alphaState = ReadSeatState(session, "alpha", 1);
                alphaState.WindowEndReason.Should().Be(HamrWindowEndReason.DurationElapsed);
                alphaState.WindowDigest!.Ticks.Should().Be(30);
            }

            // 4. Staggered 60s + 10s holds wake independently, MaxWindowDurationSec clamps target,
            //    and same-tick own DurationElapsed beats peer BreakWhen.
            {
                var dir = Path.Combine(_tempDir, "staggered_clamp_tie");
                var seatA = new FakeHamrSeat("seatA", actorId: 1u, teamId: 1u);
                var seatB = new FakeHamrSeat("seatB", actorId: 2u, teamId: 2u);
                var host = new FakeMultiSeatHost(new[] { seatA, seatB });
                var session = new HamrSession(
                    host,
                    new HamrSessionOptions(dir)
                    {
                        DefaultCaptureMode = HamrCaptureMode.None,
                        EnableVideoEncoding = false,
                        MaxWindowDurationSec = 1.0
                    },
                    EinherjarRegistry.Default,
                    new FfmpegFrameRecorder(probeOnInit: false));
                session.BeginSession();

                // seatA requests 60s (clamped to 1.0s), seatB requests 0.5s (both holding).
                // On tick 30 (t=0.5s), seatB's own duration elapses while seatA stays holding until 1.0s.
                WriteSeatCmd(session, "seatA", 1, new HamrStepCommand { AutoHold = true, DurationS = 60.0, Mode = HamrMode.Intent });
                WriteSeatCmd(session, "seatB", 1, new HamrStepCommand { AutoHold = true, DurationS = 0.5, Mode = HamrMode.Intent });
                PumpStep(session, host, simDt: 1.0 / 60.0);

                session.IsSeatHolding("seatA").Should().BeTrue();
                session.IsSeatHolding("seatB").Should().BeFalse();
                ReadSeatState(session, "seatB", 1).WindowEndReason.Should().Be(HamrWindowEndReason.DurationElapsed);

                // Next sub-window: seatB submits 1.0s with BreakWhen firing at t=0.5s (same tick seatA's clamped 1.0s elapses).
                WriteSeatCmd(session, "seatB", 2, new HamrStepCommand
                {
                    DurationS = 1.0,
                    Mode = HamrMode.Intent,
                    BreakWhen = new List<HamrBreakRuleDto> { new HamrBreakRuleDto { Name = "half_s", When = "window.elapsed >= 0.5" } }
                });
                PumpStep(session, host, simDt: 1.0 / 60.0);

                session.IsSeatHolding("seatA").Should().BeFalse();
                ReadSeatState(session, "seatB", 2).WindowEndReason.Should().Be(HamrWindowEndReason.BreakWhen);
                // Branch 3: seatA's own duration elapsed on the exact same tick -> DurationElapsed beats peer BreakWhen!
                HamrStepState seatAState = ReadSeatState(session, "seatA", 1);
                seatAState.WindowEndReason.Should().Be(HamrWindowEndReason.DurationElapsed);
                seatAState.WindowDigest!.Ticks.Should().Be(60);
            }
        }

        [Test]
        public void HamrStepPy_AutoHoldFlags_AndContiguousPerSeatStepIndex()
        {
            string scriptPath = LocateHamrStepPy();
            File.Exists(scriptPath).Should().BeTrue();

            var strategic = new FakeHamrSeat("strategic", actorId: 1u, teamId: 1u);
            var tactical = new FakeHamrSeat("tactical", actorId: 2u, teamId: 2u);
            var host = new FakeMultiSeatHost(new[] { strategic, tactical });
            var session = new HamrSession(
                host,
                new HamrSessionOptions(_tempDir) { DefaultCaptureMode = HamrCaptureMode.None, EnableVideoEncoding = false },
                EinherjarRegistry.Default,
                new FfmpegFrameRecorder(probeOnInit: false));
            session.BeginSession();

            // 1. All 4 duration_s / auto_hold_until_s conflict combinations must be rejected (non-zero exit).
            var conflict1 = RunPython(scriptPath, $"--session-dir \"{_tempDir}\" --seat strategic --duration 5.0 --auto-hold-until 10.0");
            conflict1.ExitCode.Should().NotBe(0);

            var conflict2 = RunPython(scriptPath, $"--session-dir \"{_tempDir}\" --seat strategic --cmd-json \"{{\\\"duration_s\\\": 5.0}}\" --auto-hold-until 10.0");
            conflict2.ExitCode.Should().NotBe(0);

            var conflict3 = RunPython(scriptPath, $"--session-dir \"{_tempDir}\" --seat strategic --cmd-json \"{{\\\"auto_hold_until_s\\\": 10.0}}\" --duration 5.0");
            conflict3.ExitCode.Should().NotBe(0);

            var conflict4 = RunPython(scriptPath, $"--session-dir \"{_tempDir}\" --seat strategic --cmd-json \"{{\\\"duration_s\\\": 5.0, \\\"auto_hold_until_s\\\": 10.0}}\"");
            conflict4.ExitCode.Should().NotBe(0);

            // 2. Drive strategic with --auto-hold-until 0.5 and tactical with 2x 0.25s, then --quit --auto-hold-until 0.5 (must NOT synthesize duration_s=0.0).
            var stratTask = Task.Run(() => RunPython(scriptPath, $"--session-dir \"{_tempDir}\" --seat strategic --mode intent --intent hold --auto-hold-until 0.5 --timeout 10"));
            var tacTask1 = Task.Run(() => RunPython(scriptPath, $"--session-dir \"{_tempDir}\" --seat tactical --mode intent --intent hold --duration 0.25 --timeout 10"));

            // Wait for cmd_0001.json from both seats and pump sub-window 1.
            DateTime deadline = DateTime.UtcNow.AddSeconds(10);
            while (session.NextStepIndex < 2 && DateTime.UtcNow < deadline)
            {
                if (session.Phase == HamrSessionPhase.RunningWindow)
                {
                    session.StepSimulationTick(1.0 / 60.0);
                }
                session.StepProcessFrame(1.0 / 60.0);
                Thread.Sleep(5);
            }
            session.NextStepIndex.Should().Be(2);
            session.IsSeatHolding("strategic").Should().BeTrue();
            tacTask1.GetAwaiter().GetResult().ExitCode.Should().Be(0);

            // Sub-window 2: tactical submits 0.25s -> strategic wakes on state_0001.json.
            var tacTask2 = Task.Run(() => RunPython(scriptPath, $"--session-dir \"{_tempDir}\" --seat tactical --mode intent --intent hold --duration 0.25 --timeout 10"));
            deadline = DateTime.UtcNow.AddSeconds(10);
            while (session.NextStepIndex < 3 && DateTime.UtcNow < deadline)
            {
                if (session.Phase == HamrSessionPhase.RunningWindow)
                {
                    session.StepSimulationTick(1.0 / 60.0);
                }
                session.StepProcessFrame(1.0 / 60.0);
                Thread.Sleep(5);
            }
            session.NextStepIndex.Should().Be(3);
            session.IsSeatHolding("strategic").Should().BeFalse();
            stratTask.GetAwaiter().GetResult().ExitCode.Should().Be(0);
            tacTask2.GetAwaiter().GetResult().ExitCode.Should().Be(0);

            // Step 2 on strategic (contiguous cmd_0002.json): --quit --auto-hold-until 0.5 must succeed without synthesizing duration_s=0.0.
            var stratQuitTask = Task.Run(() => RunPython(scriptPath, $"--session-dir \"{_tempDir}\" --seat strategic --quit --auto-hold-until 0.5 --timeout 10"));
            var tacQuitTask = Task.Run(() => RunPython(scriptPath, $"--session-dir \"{_tempDir}\" --seat tactical --quit --timeout 10"));
            deadline = DateTime.UtcNow.AddSeconds(10);
            while (session.Phase != HamrSessionPhase.Done && DateTime.UtcNow < deadline)
            {
                if (session.Phase == HamrSessionPhase.RunningWindow)
                {
                    session.StepSimulationTick(1.0 / 60.0);
                }
                session.StepProcessFrame(1.0 / 60.0);
                Thread.Sleep(5);
            }
            var stratQuitRes = stratQuitTask.GetAwaiter().GetResult();
            stratQuitRes.ExitCode.Should().Be(0, stratQuitRes.StdErr);
            tacQuitTask.GetAwaiter().GetResult().ExitCode.Should().Be(0);

            string stratCmd2Raw = File.ReadAllText(Path.Combine(session.GetSeatDir("strategic"), "cmd_0002.json"));
            stratCmd2Raw.Should().Contain("\"auto_hold_until_s\": 0.5");
            stratCmd2Raw.Should().NotContain("\"duration_s\"");
        }

        [Test]
        public void MultiSeat_PrivilegeIsolation_ScenarioPathTraversal_AndStepPyLargeStepAndInflightGuard()
        {
            // 1. Non-privileged multi-seat participants cannot execute global director/rewind/camera/reset ops.
            string privDir = Path.Combine(_tempDir, "priv_isolation");
            string scenariosDir = Path.Combine(_tempDir, "scenarios");
            Directory.CreateDirectory(scenariosDir);

            var director = new FakePrivilegedHamrSeat("director", actorId: 1u, teamId: 1u, allowDirectorOps: true);
            var player = new FakeHamrSeat("player", actorId: 2u, teamId: 2u);
            var host = new FakeFullMultiSeatHost(new[] { director, player });
            var registry = new EinherjarRegistry();
            var countingBrain = new CountingBrain(EinherjarBrains.Goap);
            registry.Register(() => countingBrain, EinherjarBrainArchitecture.Goap, EinherjarBrains.Goap.WireName);

            var session = new HamrSession(
                host,
                new HamrSessionOptions(privDir)
                {
                    DefaultCaptureMode = HamrCaptureMode.None,
                    EnableVideoEncoding = false,
                    ScenarioBaseDir = scenariosDir
                },
                registry,
                new FfmpegFrameRecorder(probeOnInit: false));
            session.BeginSession();

            // Step 1: director starts Brain("goap"); player tries ALL global ops without privilege -> ALL rejected!
            WriteSeatCmd(session, "director", 1, new HamrStepCommand { DurationS = 0.1, Mode = HamrMode.Brain, BrainId = "goap" });
            WriteSeatCmd(session, "player", 1, new HamrStepCommand
            {
                DurationS = 0.1,
                Mode = HamrMode.Intent,
                ScenarioPath = "valid.json",
                Rewind = new HamrRewindRequestDto { Bookmark = "start" },
                Cues = new List<HamrTimelineCueDto> { new HamrTimelineCueDto { Kind = "wave" } },
                CameraRig = new HamrCameraRigDto { Name = "hijack", Mode = "free" },
                Reshoot = new HamrReshootRequestDto { TakeId = "take_01" },
                DevOps = new List<HamrDevOp> { new HamrDevOp { Reset = true } }
            });
            PumpStep(session, host, simDt: 1.0 / 60.0);

            host.ApplyScenarioCalls.Should().Be(0);
            host.RewindCalls.Should().Be(0);
            host.ScheduleCuesCalls.Should().Be(0);
            host.SetCameraRigCalls.Should().Be(0);
            host.ReshootCalls.Should().Be(0);
            player.DevOpsApplied.Should().BeEmpty();
            countingBrain.ResetCount.Should().Be(1, "unprivileged player Reset must not reset director's brain");

            HamrStepState player1 = ReadSeatState(session, "player", 1);
            player1.Events.Should().Contain(e => e.Contains("Unauthorized:") && e.Contains("scenario"));
            player1.Events.Should().Contain(e => e.Contains("Unauthorized:") && e.Contains("rewind"));
            player1.Events.Should().Contain(e => e.Contains("Unauthorized:") && e.Contains("cues"));
            player1.Events.Should().Contain(e => e.Contains("Unauthorized:") && e.Contains("camera_rig"));
            player1.Events.Should().Contain(e => e.Contains("Unauthorized:") && e.Contains("reshoot"));
            player1.Events.Should().Contain(e => e.Contains("Unauthorized:") && e.Contains("reset"));

            // Step 2: Privileged director seat rejects path traversal & rooted escape in ScenarioPath, accepts safe relative path.
            WriteSeatCmd(session, "director", 2, new HamrStepCommand { DurationS = 0.0, ScenarioPath = "../escape.json" });
            WriteSeatCmd(session, "player", 2, new HamrStepCommand { DurationS = 0.0 });
            PumpStep(session, host, simDt: 1.0 / 60.0);
            host.ApplyScenarioCalls.Should().Be(0);
            ReadSeatState(session, "director", 2).Events.Should().Contain(e => e.Contains("Invalid scenario_path") && e.Contains(".."));

            string rootedOutside = Path.Combine(_tempDir, "outside.json");
            WriteSeatCmd(session, "director", 3, new HamrStepCommand { DurationS = 0.0, ScenarioPath = rootedOutside });
            WriteSeatCmd(session, "player", 3, new HamrStepCommand { DurationS = 0.0 });
            PumpStep(session, host, simDt: 1.0 / 60.0);
            host.ApplyScenarioCalls.Should().Be(0);
            ReadSeatState(session, "director", 3).Events.Should().Contain(e => e.Contains("Invalid scenario_path"));

            WriteSeatCmd(session, "director", 4, new HamrStepCommand { DurationS = 0.0, ScenarioPath = "arena/level1.json" });
            WriteSeatCmd(session, "player", 4, new HamrStepCommand { DurationS = 0.0 });
            PumpStep(session, host, simDt: 1.0 / 60.0);
            host.ApplyScenarioCalls.Should().Be(1);
            host.LastScenarioPath.Should().Be(Path.GetFullPath(Path.Combine(scenariosDir, "arena/level1.json")));

            // 2. hamr_step.py: _next_step_index handles >9999 and avoids overwriting in-flight cmd_NNNN.json.
            string scriptPath = LocateHamrStepPy();
            string pyDir = Path.Combine(_tempDir, "step_py_overflow");
            Directory.CreateDirectory(pyDir);
            File.WriteAllText(Path.Combine(pyDir, "ready.json"), "{\"step\":0}");
            File.WriteAllText(Path.Combine(pyDir, "state_10000.json"), "{\"step\":10000}");
            File.WriteAllText(Path.Combine(pyDir, "cmd_10001.json"), "{\"duration_s\":0}");

            var pyTask = Task.Run(() => RunPython(scriptPath, $"--session-dir \"{pyDir}\" --mode intent --intent hold --duration 0 --timeout 10"));
            string expectedCmd = Path.Combine(pyDir, "cmd_10002.json");
            DateTime waitDeadline = DateTime.UtcNow.AddSeconds(10);
            while (!File.Exists(expectedCmd) && DateTime.UtcNow < waitDeadline)
            {
                Thread.Sleep(10);
            }
            File.Exists(expectedCmd).Should().BeTrue("step index after state_10000 + in-flight cmd_10001 must be 10002");
            File.WriteAllText(Path.Combine(pyDir, "state_10002.json"), "{\"step\":10002}");
            pyTask.GetAwaiter().GetResult().ExitCode.Should().Be(0);
            File.ReadAllText(Path.Combine(pyDir, "cmd_10001.json")).Should().Be("{\"duration_s\":0}");
        }

        [Test]
        public void Round2Blockers_PrivilegeExtraCamerasBookmarkDevOps_ForfeitQuitTerminalOnce_MalformedJsonIsolation_AndStepPyGuards()
        {
            // Blocker 1: unprivileged seats are blocked from extra_cameras, bookmark, ALL dev_ops (teleport/swap/custom/reset),
            //            and TakeId / Bookmarks are omitted from unprivileged state snapshots.
            {
                string dir = Path.Combine(_tempDir, "r2_blocker1");
                var director = new FakePrivilegedHamrSeat("director", actorId: 1u, teamId: 1u, allowDirectorOps: true);
                var player = new FakeHamrSeat("player", actorId: 2u, teamId: 2u);
                var host = new FakeFullMultiSeatHost(new[] { director, player });
                var session = new HamrSession(
                    host,
                    new HamrSessionOptions(dir)
                    {
                        DefaultCaptureMode = HamrCaptureMode.FrameOnly,
                        WindowEndSettleFrames = 0,
                        EnableVideoEncoding = false
                    },
                    EinherjarRegistry.Default,
                    new FfmpegFrameRecorder(probeOnInit: false));
                session.BeginSession();

                WriteSeatCmd(session, "director", 1, new HamrStepCommand
                {
                    DurationS = 0.05,
                    Bookmark = "secret_dir_bookmark",
                    ExtraCameras = new List<HamrCameraRigDto> { new HamrCameraRigDto { Name = "dir_cam" } }
                });
                WriteSeatCmd(session, "player", 1, new HamrStepCommand
                {
                    DurationS = 0.05,
                    Bookmark = "hijack_bookmark",
                    ExtraCameras = new List<HamrCameraRigDto> { new HamrCameraRigDto { Name = "player_cam" } },
                    DevOps = new List<HamrDevOp>
                    {
                        new HamrDevOp { Teleport = new[] { 99f, 0f, 99f } },
                        new HamrDevOp { SwapArchetype = "boss_hull" },
                        new HamrDevOp { CustomOp = "god_mode", CustomPayload = "true" }
                    }
                });
                PumpStep(session, host, simDt: 1.0 / 60.0);

                host.RecordedBookmarks.Should().Equal("secret_dir_bookmark");
                player.DevOpsApplied.Should().BeEmpty("unprivileged seat must not invoke ANY dev_ops");

                HamrStepState dir1 = ReadSeatState(session, "director", 1);
                dir1.TakeId.Should().Be("take_01");
                dir1.Bookmarks.Should().ContainSingle(b => b.Name == "secret_dir_bookmark");
                dir1.ExtraCameraClips.Should().ContainSingle(c => c.Camera == "dir_cam");

                HamrStepState player1 = ReadSeatState(session, "player", 1);
                player1.TakeId.Should().BeNull("unprivileged seat must not receive global TakeId");
                player1.Bookmarks.Should().BeNull("unprivileged seat must not receive global Bookmarks");
                player1.ExtraCameraClips.Should().BeNull();
                player1.Events.Should().Contain(e => e.Contains("Unauthorized:") && e.Contains("extra_cameras"));
                player1.Events.Should().Contain(e => e.Contains("Unauthorized:") && e.Contains("bookmark"));
                player1.Events.Should().Contain(e => e.Contains("Unauthorized:") && e.Contains("teleport"));
                player1.Events.Should().Contain(e => e.Contains("Unauthorized:") && e.Contains("swap_archetype"));
                player1.Events.Should().Contain(e => e.Contains("Unauthorized:") && e.Contains("custom_op"));
            }

            // Blocker 2: Forfeited and Quit seats emit terminal snapshot ONCE, then never refresh LatestSummary,
            //            never write state_NNNN.json, and never increment NextStepIndex on subsequent windows.
            {
                string dir = Path.Combine(_tempDir, "r2_blocker2");
                var alpha = new FakeHamrSeat("alpha", actorId: 1u, teamId: 1u);
                var beta = new FakeHamrSeat("beta", actorId: 2u, teamId: 2u);
                var host = new FakeMultiSeatHost(new[] { alpha, beta });
                var session = new HamrSession(
                    host,
                    new HamrSessionOptions(dir)
                    {
                        DefaultCaptureMode = HamrCaptureMode.None,
                        EnableVideoEncoding = false,
                        SeatCommandTimeoutSec = 0.5,
                        SeatTimeoutPolicy = HamrSeatTimeoutPolicy.Forfeit
                    },
                    EinherjarRegistry.Default,
                    new FfmpegFrameRecorder(probeOnInit: false));
                session.BeginSession();

                // Step 1: alpha submits, beta times out -> beta forfeits and emits state_0001.json ONCE.
                WriteSeatCmd(session, "alpha", 1, new HamrStepCommand { DurationS = 0.1, Mode = HamrMode.Intent });
                session.StepProcessFrame(0.6);
                PumpStep(session, host, simDt: 1.0 / 60.0);

                File.Exists(Path.Combine(session.GetSeatDir("beta"), "state_0001.json")).Should().BeTrue();
                session.GetSeatNextStepIndex("beta").Should().Be(2);

                // Step 2: alpha moves & runs solo; beta must NOT get state_0002.json or increment NextStepIndex!
                WriteSeatCmd(session, "alpha", 2, new HamrStepCommand { DurationS = 0.1, Mode = HamrMode.Intent });
                PumpStep(session, host, simDt: 1.0 / 60.0);

                File.Exists(Path.Combine(session.GetSeatDir("beta"), "state_0002.json")).Should().BeFalse();
                session.GetSeatNextStepIndex("beta").Should().Be(2);
            }

            // Blocker 3: Malformed JSON in multi-seat isolates ONLY the offending seat without triggering TerminateSession!
            {
                string dir = Path.Combine(_tempDir, "r2_blocker3");
                var host = CreateTwoSeatHost();
                var session = new HamrSession(
                    host,
                    new HamrSessionOptions(dir)
                    {
                        DefaultCaptureMode = HamrCaptureMode.None,
                        EnableVideoEncoding = false,
                        SeatQuitPolicy = HamrSeatQuitPolicy.TerminateSession
                    },
                    EinherjarRegistry.Default,
                    new FfmpegFrameRecorder(probeOnInit: false));
                session.BeginSession();

                File.WriteAllText(Path.Combine(session.GetSeatDir("beta"), "cmd_0001.json"), "{ invalid json !!!");
                for (int i = 0; i < 16; i++)
                {
                    session.StepProcessFrame(1.0 / 60.0);
                }

                session.Phase.Should().Be(HamrSessionPhase.IdleWaitingForCommand, "malformed JSON on beta must NOT trigger TerminateSession");
                host.QuitRequested.Should().BeFalse();
                host.StatusChanges.Should().ContainSingle(x => x.SeatId == "beta" && x.Status == HamrSeatStatus.Forfeited);

                HamrStepState beta1 = ReadSeatState(session, "beta", 1);
                beta1.SeatStatus.Should().Be(HamrSeatStatus.Forfeited);
                beta1.Quit.Should().BeFalse();
                beta1.Events.Should().Contain(e => e.StartsWith("Failed reading '", StringComparison.Ordinal));

                // Healthy alpha continues and completes step 1 cleanly, then quits cleanly.
                WriteSeatCmd(session, "alpha", 1, new HamrStepCommand { DurationS = 0.05, Mode = HamrMode.Intent });
                PumpStep(session, host, simDt: 1.0 / 60.0);
                ReadSeatState(session, "alpha", 1).SeatStatus.Should().Be(HamrSeatStatus.Active);
                File.Exists(Path.Combine(session.GetSeatDir("beta"), "state_0002.json")).Should().BeFalse();
            }

            // Blocker 3 (hamr_step.py): rejects NaN/Inf/negative handle, handles UTF-8 BOM, refuses missing --seat without phantom dirs.
            {
                string scriptPath = LocateHamrStepPy();
                string pyDir = Path.Combine(_tempDir, "r2_steppy");
                Directory.CreateDirectory(pyDir);
                // Write ready.json with UTF-8 BOM.
                File.WriteAllText(Path.Combine(pyDir, "ready.json"), "{\"step\":0,\"is_multi_seat\":true,\"seats\":[{\"seat_id\":\"alpha\"}]}", new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
                Directory.CreateDirectory(Path.Combine(pyDir, "seats", "alpha"));
                File.WriteAllText(Path.Combine(pyDir, "seats", "alpha", "ready.json"), "{\"step\":0}", new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

                RunPython(scriptPath, $"--session-dir \"{pyDir}\" --seat alpha --pos 1 nan 3 --duration 0").ExitCode.Should().NotBe(0);
                RunPython(scriptPath, $"--session-dir \"{pyDir}\" --seat alpha --duration inf").ExitCode.Should().NotBe(0);
                RunPython(scriptPath, $"--session-dir \"{pyDir}\" --seat alpha --target-handle -1 --duration 0").ExitCode.Should().NotBe(0);
                RunPython(scriptPath, $"--session-dir \"{pyDir}\" --seat alpha --target-handle 18446744073709551616 --duration 0").ExitCode.Should().NotBe(0);
                RunPython(scriptPath, $"--session-dir \"{pyDir}\" --seat alpha --timeout -1 --duration 0").ExitCode.Should().NotBe(0);
                RunPython(scriptPath, $"--session-dir \"{pyDir}\" --seat alpha --cmd-json \"{{\\\"duration_s\\\": NaN}}\"").ExitCode.Should().NotBe(0);

                var missingSeat = RunPython(scriptPath, $"--session-dir \"{pyDir}\" --seat phantom_seat --duration 0");
                missingSeat.ExitCode.Should().NotBe(0);
                Directory.Exists(Path.Combine(pyDir, "seats", "phantom_seat")).Should().BeFalse("must not create phantom seat directories");

                var bomList = RunPython(scriptPath, $"--session-dir \"{pyDir}\" --list-seats");
                bomList.ExitCode.Should().Be(0, bomList.StdErr);
                bomList.StdOut.Should().Contain("alpha");
            }

            // Soul R2B HIGH: timeout-forfeited seat emits terminal snapshot immediately BEFORE BeginSynchronizedCommands(),
            // preserving PendingTimeoutMessage even when surviving peer submits policy_compile_error or scenario.
            foreach (string peerAction in new[] { "compile_error", "scenario" })
            {
                string dir = Path.Combine(_tempDir, "r2b_timeout_forfeit_" + peerAction);
                var alpha = new FakePrivilegedHamrSeat("alpha", actorId: 1u, teamId: 1u, allowDirectorOps: true);
                var beta = new FakeHamrSeat("beta", actorId: 2u, teamId: 2u);
                var host = new FakeFullMultiSeatHost(new[] { alpha, beta });
                var session = new HamrSession(
                    host,
                    new HamrSessionOptions(dir)
                    {
                        DefaultCaptureMode = HamrCaptureMode.None,
                        EnableVideoEncoding = false,
                        SeatCommandTimeoutSec = 0.5,
                        SeatTimeoutPolicy = HamrSeatTimeoutPolicy.Forfeit
                    },
                    EinherjarRegistry.Default,
                    new FfmpegFrameRecorder(probeOnInit: false));
                session.BeginSession();

                WriteSeatCmd(session, "alpha", 1, peerAction == "compile_error"
                    ? new HamrStepCommand { DurationS = 0.1, PolicySource = "invalid syntax @@@" }
                    : new HamrStepCommand { DurationS = 0.1, ScenarioPath = "arena.json" });

                session.StepProcessFrame(0.6);

                // Even before any window runs (and even on policy_compile_error or scenario), beta's terminal state_0001.json is emitted!
                File.Exists(Path.Combine(session.GetSeatDir("beta"), "state_0001.json")).Should().BeTrue();
                HamrStepState beta1 = ReadSeatState(session, "beta", 1);
                beta1.SeatStatus.Should().Be(HamrSeatStatus.Forfeited);
                beta1.WindowEndReason.Should().Be(HamrWindowEndReason.ZeroDuration);
                beta1.Events.Should().Contain(e => e.Contains("command timeout") && e.Contains("forfeited"));
                session.GetSeatNextStepIndex("beta").Should().Be(2);

                if (peerAction == "scenario")
                {
                    PumpStep(session, host, simDt: 1.0 / 60.0);
                }
                File.Exists(Path.Combine(session.GetSeatDir("beta"), "state_0002.json")).Should().BeFalse();
                session.GetSeatNextStepIndex("beta").Should().Be(2);
            }
        }

        [Test]
        public void MultiSeat_Round3_TimedOutHoldCompileErrorRecovery_AbortedFrameCleanup_AndHamrStepPy()
        {
            // 1. TimedOutHold + non-terminating PolicyCompileError must restore TimedOutHold seat to Active (not strand it).
            {
                string dir = Path.Combine(_tempDir, "r3_timeout_compile_recover");
                var host = CreateTwoSeatHost();
                var session = new HamrSession(
                    host,
                    new HamrSessionOptions(dir)
                    {
                        DefaultCaptureMode = HamrCaptureMode.None,
                        EnableVideoEncoding = false,
                        SeatCommandTimeoutSec = 0.5,
                        SeatTimeoutPolicy = HamrSeatTimeoutPolicy.HoldOnce
                    },
                    EinherjarRegistry.Default,
                    new FfmpegFrameRecorder(probeOnInit: false));
                session.BeginSession();

                // Alpha submits an invalid policy; beta misses the 0.5s barrier timeout (HoldOnce -> TimedOutHold).
                WriteSeatCmd(session, "alpha", 1, new HamrStepCommand { DurationS = 0.1, PolicySource = "invalid syntax @@@" });
                session.StepProcessFrame(0.6);

                // Alpha got PolicyCompileError on step 1; beta got NO snapshot (window never ran) and must be Active again!
                HamrStepState alpha1 = ReadSeatState(session, "alpha", 1);
                alpha1.WindowEndReason.Should().Be(HamrWindowEndReason.PolicyCompileError);
                File.Exists(Path.Combine(session.GetSeatDir("beta"), "state_0001.json")).Should().BeFalse();

                // Now BOTH alpha (step 2) and beta (step 1) submit valid commands and advance together!
                WriteSeatCmd(session, "alpha", 2, new HamrStepCommand { Mode = HamrMode.Intent, Intent = new HamrIntentDto { Kind = TacticalIntentKind.Hold }, DurationS = 0.1 });
                WriteSeatCmd(session, "beta", 1, new HamrStepCommand { Mode = HamrMode.Intent, Intent = new HamrIntentDto { Kind = TacticalIntentKind.Hold }, DurationS = 0.1 });
                PumpStep(session, host, simDt: 1.0 / 60.0);

                HamrStepState alpha2 = ReadSeatState(session, "alpha", 2);
                HamrStepState beta1 = ReadSeatState(session, "beta", 1);
                alpha2.WindowEndReason.Should().Be(HamrWindowEndReason.DurationElapsed);
                beta1.WindowEndReason.Should().Be(HamrWindowEndReason.DurationElapsed);
                beta1.SeatStatus.Should().Be(HamrSeatStatus.Active);
            }

            // 2. ClearCompletedWindowState cleans up aborted frames_NNNN/ PNG dirs on reset/rewind when KeepFramePngs == false.
            {
                string dir = Path.Combine(_tempDir, "r3_reset_frame_cleanup");
                var alpha = new FakePrivilegedHamrSeat("alpha", actorId: 1u, teamId: 1u, allowDirectorOps: true);
                var beta = new FakeHamrSeat("beta", actorId: 2u, teamId: 2u);
                var host = new FakeFullMultiSeatHost(new[] { alpha, beta });
                var session = new HamrSession(
                    host,
                    new HamrSessionOptions(dir)
                    {
                        DefaultCaptureMode = HamrCaptureMode.VideoAndFrame,
                        DefaultCaptureFps = 10.0,
                        EnableVideoEncoding = true,
                        WindowEndSettleFrames = 0,
                        KeepFramePngs = false
                    },
                    EinherjarRegistry.Default,
                    new FfmpegFrameRecorder(probeOnInit: false));
                session.BeginSession();

                // Beta enters auto_hold for 10s (creating frames_0001/ PNGs during step 1 sub-window); alpha runs 0.2s.
                WriteSeatCmd(session, "alpha", 1, new HamrStepCommand { Mode = HamrMode.Intent, Intent = new HamrIntentDto { Kind = TacticalIntentKind.Hold }, DurationS = 0.2 });
                WriteSeatCmd(session, "beta", 1, new HamrStepCommand { Mode = HamrMode.Intent, Intent = new HamrIntentDto { Kind = TacticalIntentKind.Hold }, DurationS = 10.0, AutoHold = true });
                PumpStep(session, host, simDt: 1.0 / 60.0);

                string betaFramesDir = Path.Combine(session.GetSeatDir("beta"), "frames_0001");
                Directory.Exists(betaFramesDir).Should().BeTrue("holding seat should have captured sequence frames");

                // Alpha triggers scenario reset on step 2 -> aborted beta frames_0001/ must be cleaned up!
                WriteSeatCmd(session, "alpha", 2, new HamrStepCommand { Mode = HamrMode.Intent, Intent = new HamrIntentDto { Kind = TacticalIntentKind.Hold }, DurationS = 0.1, ScenarioPath = "arena.json" });
                PumpStep(session, host, simDt: 1.0 / 60.0);
                Directory.Exists(betaFramesDir).Should().BeFalse("KeepFramePngs=false must clean aborted frames_0001 on reset/scenario");
            }

            // 3. hamr_step.py: --step <= 0, --boost with action_mask: null, and _wait_json fast-fail on terminal state / persistent invalid JSON.
            {
                string scriptPath = LocateHamrStepPy();
                string pyDir = Path.Combine(_tempDir, "r3_steppy");
                Directory.CreateDirectory(pyDir);
                File.WriteAllText(Path.Combine(pyDir, "ready.json"), "{\"step\":0}");

                // --step 0 and --step -1 rejected with exit code 2
                var step0 = RunPython(scriptPath, $"--session-dir \"{pyDir}\" --step 0 --duration 0");
                step0.ExitCode.Should().Be(2);
                step0.StdErr.Should().Contain("--step");
                RunPython(scriptPath, $"--session-dir \"{pyDir}\" --step -3 --duration 0").ExitCode.Should().Be(2);

                // --boost with "action_mask": null must succeed (sets action_mask = 1)
                File.WriteAllText(Path.Combine(pyDir, "state_0001.json"), "{\"step\":1}");
                var boostNull = RunPython(scriptPath, $"--session-dir \"{pyDir}\" --step 1 --boost --cmd-json \"{{\\\"raw\\\":{{\\\"action_mask\\\":null}}}}\" --duration 0");
                boostNull.ExitCode.Should().Be(0, boostNull.StdErr);
                using (var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(pyDir, "cmd_0001.json"))))
                {
                    doc.RootElement.GetProperty("raw").GetProperty("action_mask").GetInt32().Should().Be(1);
                }

                // _wait_json fails fast when prior state_0001.json is forfeited (does NOT wait full --timeout 10s)
                File.WriteAllText(Path.Combine(pyDir, "state_0001.json"), "{\"step\":1,\"seat_status\":\"forfeited\"}");
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var forfeitedRes = RunPython(scriptPath, $"--session-dir \"{pyDir}\" --step 2 --duration 0 --timeout 10");
                sw.Stop();
                forfeitedRes.ExitCode.Should().NotBe(0);
                sw.Elapsed.TotalSeconds.Should().BeLessThan(3.0, "waiting on forfeited seat must fail fast");

                // _wait_json fails fast on persistent invalid JSON (does NOT wait full --timeout 10s)
                string badDir = Path.Combine(_tempDir, "r3_steppy_badjson");
                Directory.CreateDirectory(badDir);
                File.WriteAllText(Path.Combine(badDir, "ready.json"), "{not valid json");
                sw.Restart();
                var badJsonRes = RunPython(scriptPath, $"--session-dir \"{badDir}\" --schema --timeout 10");
                sw.Stop();
                badJsonRes.ExitCode.Should().NotBe(0);
                sw.Elapsed.TotalSeconds.Should().BeLessThan(3.0, "persistent invalid JSON must fail fast");
            }
        }

        [Test]
        public void MultiSeat_Round4_PolicyCompileErrorTimeoutBypass_AndConsecutiveCompileErrorForfeit()
        {
            // 1. Repeated policy_compile_error from one seat must NOT reset IdleTimeoutSec or SeatCommandTimeoutSec.
            {
                string dir = Path.Combine(_tempDir, "r4_compile_err_timeout");
                var host = CreateTwoSeatHost();
                var session = new HamrSession(
                    host,
                    new HamrSessionOptions(dir)
                    {
                        DefaultCaptureMode = HamrCaptureMode.None,
                        EnableVideoEncoding = false,
                        IdleTimeoutSec = 2.0,
                        SeatCommandTimeoutSec = 0.5,
                        SeatTimeoutPolicy = HamrSeatTimeoutPolicy.Forfeit
                    },
                    EinherjarRegistry.Default,
                    new FfmpegFrameRecorder(probeOnInit: false));
                session.BeginSession();

                // Alpha submits a valid command; barrier wait advances to 0.25s (< 0.5s).
                WriteSeatCmd(session, "alpha", 1, new HamrStepCommand { Mode = HamrMode.Intent, Intent = new HamrIntentDto { Kind = TacticalIntentKind.Hold }, DurationS = 0.1 });
                session.StepProcessFrame(0.25);

                // Beta spams two invalid policies -> rejected immediately without resetting _barrierWaitElapsedSec (0.25s)!
                WriteSeatCmd(session, "beta", 1, new HamrStepCommand { DurationS = 0.1, PolicySource = "invalid syntax @@@" });
                session.StepProcessFrame(0.05);
                HamrStepState beta1 = ReadSeatState(session, "beta", 1);
                beta1.WindowEndReason.Should().Be(HamrWindowEndReason.PolicyCompileError);
                beta1.SeatStatus.Should().Be(HamrSeatStatus.Active);
                host.StatusChanges.Should().BeEmpty();

                WriteSeatCmd(session, "beta", 2, new HamrStepCommand { DurationS = 0.1, PolicySource = "still invalid @@@" });
                session.StepProcessFrame(0.05);
                ReadSeatState(session, "beta", 2).WindowEndReason.Should().Be(HamrWindowEndReason.PolicyCompileError);

                // Advancing 0.30s brings barrier wait to 0.25 + 0.30 = 0.55s >= 0.5s (would have been 0.30s < 0.5s if compile errors reset it!).
                session.StepProcessFrame(0.30);
                host.StatusChanges.Should().Contain(("beta", HamrSeatStatus.Forfeited));
                HamrStepState beta3 = ReadSeatState(session, "beta", 3);
                beta3.SeatStatus.Should().Be(HamrSeatStatus.Forfeited);
                beta3.Events.Should().Contain(e => e.Contains("command timeout") && e.Contains("forfeited"));
            }

            // 2. IdleTimeoutSec is also preserved when a seat spams compile errors before any peer submits.
            {
                string dir = Path.Combine(_tempDir, "r4_compile_err_idle_timeout");
                var host = CreateTwoSeatHost();
                var session = new HamrSession(
                    host,
                    new HamrSessionOptions(dir)
                    {
                        DefaultCaptureMode = HamrCaptureMode.None,
                        EnableVideoEncoding = false,
                        IdleTimeoutSec = 0.6,
                        SeatCommandTimeoutSec = 0.0
                    },
                    EinherjarRegistry.Default,
                    new FfmpegFrameRecorder(probeOnInit: false));
                session.BeginSession();

                session.StepProcessFrame(0.25);
                WriteSeatCmd(session, "beta", 1, new HamrStepCommand { DurationS = 0.1, PolicySource = "invalid @@@" });
                session.StepProcessFrame(0.25);
                session.Phase.Should().Be(HamrSessionPhase.IdleWaitingForCommand);

                // 0.25 + 0.25 + 0.15 = 0.65s >= IdleTimeoutSec (0.6s) -> session exits cleanly despite compile error!
                session.StepProcessFrame(0.15);
                session.Phase.Should().Be(HamrSessionPhase.Done);
                host.QuitRequested.Should().BeTrue();
            }

            // 3. MaxConsecutivePolicyCompileErrors forfeits offending seat cleanly (single terminal Forfeited snapshot),
            // resets consecutive count on a valid compiled command, and unblocks healthy peers.
            {
                string dir = Path.Combine(_tempDir, "r4_compile_err_forfeit");
                var host = CreateTwoSeatHost();
                var session = new HamrSession(
                    host,
                    new HamrSessionOptions(dir)
                    {
                        DefaultCaptureMode = HamrCaptureMode.None,
                        EnableVideoEncoding = false
                    },
                    EinherjarRegistry.Default,
                    new FfmpegFrameRecorder(probeOnInit: false));
                session.BeginSession();

                // Alpha submits step 1 and waits at the barrier while beta fails 14 times (< MaxConsecutivePolicyCompileErrors),
                // then beta succeeds once (resetting beta's consecutive compile-error counter to 0).
                WriteSeatCmd(session, "alpha", 1, new HamrStepCommand { Mode = HamrMode.Intent, Intent = new HamrIntentDto { Kind = TacticalIntentKind.Hold }, DurationS = 0.05 });
                session.StepProcessFrame(0.01);

                for (int k = 1; k < HamrSession.MaxConsecutivePolicyCompileErrors; k++)
                {
                    WriteSeatCmd(session, "beta", k, new HamrStepCommand { DurationS = 0.0, PolicySource = "bad syntax @@@" });
                    session.StepProcessFrame(0.01);
                    ReadSeatState(session, "beta", k).SeatStatus.Should().Be(HamrSeatStatus.Active);
                }
                host.StatusChanges.Should().BeEmpty();
                session.GetSeatNextStepIndex("alpha").Should().Be(1, "alpha's valid staged command must not be consumed by beta's compile errors");

                WriteSeatCmd(session, "beta", HamrSession.MaxConsecutivePolicyCompileErrors, new HamrStepCommand { Mode = HamrMode.Intent, Intent = new HamrIntentDto { Kind = TacticalIntentKind.Hold }, DurationS = 0.05 });
                PumpStep(session, host, simDt: 1.0 / 60.0);
                host.StatusChanges.Should().BeEmpty();
                HamrStepState betaValid = ReadSeatState(session, "beta", HamrSession.MaxConsecutivePolicyCompileErrors);
                betaValid.SeatStatus.Should().Be(HamrSeatStatus.Active);
                betaValid.WindowEndReason.Should().Be(HamrWindowEndReason.DurationElapsed);
                ReadSeatState(session, "alpha", 1).WindowEndReason.Should().Be(HamrWindowEndReason.DurationElapsed);

                // Now alpha queues a valid step 2 and waits at the barrier, while beta fails MaxConsecutivePolicyCompileErrors (15) consecutive times!
                WriteSeatCmd(session, "alpha", 2, new HamrStepCommand { Mode = HamrMode.Intent, Intent = new HamrIntentDto { Kind = TacticalIntentKind.Hold }, DurationS = 0.05 });
                session.StepProcessFrame(0.01);
                int betaBase = session.GetSeatNextStepIndex("beta");
                for (int k = 0; k < HamrSession.MaxConsecutivePolicyCompileErrors; k++)
                {
                    int step = betaBase + k;
                    WriteSeatCmd(session, "beta", step, new HamrStepCommand { DurationS = 0.05, PolicySource = "bad syntax @@@" });
                    session.StepProcessFrame(0.01);
                    if (k + 1 < HamrSession.MaxConsecutivePolicyCompileErrors)
                    {
                        ReadSeatState(session, "beta", step).SeatStatus.Should().Be(HamrSeatStatus.Active);
                    }
                    else
                    {
                        host.StatusChanges.Should().ContainSingle(c => c.SeatId == "beta" && c.Status == HamrSeatStatus.Forfeited);
                        HamrStepState term = ReadSeatState(session, "beta", step);
                        term.SeatStatus.Should().Be(HamrSeatStatus.Forfeited);
                        term.WindowEndReason.Should().Be(HamrWindowEndReason.PolicyCompileError);
                        term.PolicyTelemetry?.CompileError.Should().NotBeNullOrEmpty();
                    }
                }

                // Healthy peer alpha's queued step 2 now runs without starvation!
                PumpStep(session, host, simDt: 1.0 / 60.0);
                ReadSeatState(session, "alpha", 2).WindowEndReason.Should().Be(HamrWindowEndReason.DurationElapsed);

                // Further commands from forfeited beta are ignored (no disk flood).
                int forbiddenStep = betaBase + HamrSession.MaxConsecutivePolicyCompileErrors;
                WriteSeatCmd(session, "beta", forbiddenStep, new HamrStepCommand { DurationS = 0.05, PolicySource = "bad syntax @@@" });
                session.StepProcessFrame(0.01);
                File.Exists(Path.Combine(session.GetSeatDir("beta"), $"state_{forbiddenStep:D4}.json")).Should().BeFalse();
            }
        }

        [Test]
        public void Round4_HugeSimDtCaptureJump_FrameCleanupWithoutFfmpeg_ScenarioPathGuards_AndSchemaContainment()
        {
            // 1. O(1) capture catch-up jump completes instantaneously for huge simDt (1e16 and 3600s at 120fps) and cleans up frames when KeepFramePngs == false.
            {
                string dir = Path.Combine(_tempDir, "r4_huge_simdt");
                var host = CreateTwoSeatHost();
                var session = new HamrSession(
                    host,
                    new HamrSessionOptions(dir)
                    {
                        DefaultCaptureMode = HamrCaptureMode.VideoAndFrame,
                        DefaultCaptureFps = 120.0,
                        EnableVideoEncoding = false,
                        KeepFramePngs = false,
                        WindowEndSettleFrames = 0
                    },
                    EinherjarRegistry.Default,
                    new FfmpegFrameRecorder(probeOnInit: false));
                session.BeginSession();
                while (session.Phase == HamrSessionPhase.SettlingInitial)
                {
                    session.StepProcessFrame(1.0 / 60.0);
                }
                session.Phase.Should().Be(HamrSessionPhase.IdleWaitingForCommand);

                WriteSeatCmd(session, "alpha", 1, new HamrStepCommand { Mode = HamrMode.Intent, Intent = new HamrIntentDto { Kind = TacticalIntentKind.Hold }, DurationS = 2e16, CaptureFps = 120.0 });
                WriteSeatCmd(session, "beta", 1, new HamrStepCommand { Mode = HamrMode.Intent, Intent = new HamrIntentDto { Kind = TacticalIntentKind.Hold }, DurationS = 2e16, CaptureFps = 120.0 });

                var sw = System.Diagnostics.Stopwatch.StartNew();
                session.StepProcessFrame(1.0 / 60.0);
                session.Phase.Should().Be(HamrSessionPhase.RunningWindow);

                // First huge tick: 3600s at 120fps -> hits O(1) arithmetic jump inside RunningWindow!
                session.StepSimulationTick(3600.0);
                session.StepProcessFrame(1.0 / 60.0);
                session.Phase.Should().Be(HamrSessionPhase.RunningWindow);

                // Second huge tick: 1e16s -> hits IEEE-754 ULP guard and clamps cleanly without stalling!
                session.StepSimulationTick(1e16);
                session.StepProcessFrame(1.0 / 60.0);
                session.Phase.Should().Be(HamrSessionPhase.RunningWindow);

                // Finish the 2e16 window cleanly.
                session.StepSimulationTick(1e16);
                session.StepProcessFrame(1.0 / 60.0);
                sw.Stop();

                sw.Elapsed.TotalSeconds.Should().BeLessThan(2.0, "O(1) capture catch-up jump must not spin on huge simDt");
                session.Phase.Should().Be(HamrSessionPhase.IdleWaitingForCommand);
                ReadSeatState(session, "alpha", 1).WindowEndReason.Should().Be(HamrWindowEndReason.DurationElapsed);
                ReadSeatState(session, "beta", 1).WindowEndReason.Should().Be(HamrWindowEndReason.DurationElapsed);
                Directory.Exists(Path.Combine(session.GetSeatDir("alpha"), "frames_0001")).Should().BeFalse("KeepFramePngs=false must clean frames_0001 even without ffmpeg");
                Directory.Exists(Path.Combine(session.GetSeatDir("beta"), "frames_0001")).Should().BeFalse("KeepFramePngs=false must clean frames_0001 even without ffmpeg");
            }

            // 2. TryValidateScenarioPath rejects NTFS ADS ':' and reparse points inside ScenarioBaseDir.
            {
                HamrSession.TryValidateScenarioPath("arena.json:ads", null, out _, out string? adsErr1).Should().BeFalse();
                adsErr1.Should().Contain(":");
                HamrSession.TryValidateScenarioPath("sub/arena.json:$DATA", null, out _, out _).Should().BeFalse();
                HamrSession.TryValidateScenarioPath(@"C:\scenarios\arena.json:ads", null, out _, out _).Should().BeFalse();

                string baseDir = Path.Combine(_tempDir, "r4_scenario_base");
                string outsideDir = Path.Combine(_tempDir, "r4_scenario_outside");
                Directory.CreateDirectory(baseDir);
                Directory.CreateDirectory(outsideDir);
                File.WriteAllText(Path.Combine(outsideDir, "secret.json"), "{}");

                string junctionPath = Path.Combine(baseDir, "linked_out");
                bool createdReparse = false;
                if (OperatingSystem.IsWindows())
                {
                    using var mk = Process.Start(new ProcessStartInfo
                    {
                        FileName = "cmd.exe",
                        Arguments = $"/c mklink /J \"{junctionPath}\" \"{outsideDir}\"",
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true
                    });
                    mk?.WaitForExit(5000);
                    createdReparse = mk?.ExitCode == 0 && Directory.Exists(junctionPath);
                }
                else
                {
                    try
                    {
                        Directory.CreateSymbolicLink(junctionPath, outsideDir);
                        createdReparse = Directory.Exists(junctionPath);
                    }
                    catch
                    {
                    }
                }

                if (createdReparse)
                {
                    HamrSession.TryValidateScenarioPath("linked_out/secret.json", baseDir, out _, out string? linkErr)
                        .Should().BeFalse("reparse points inside ScenarioBaseDir must be rejected");
                    linkErr.Should().Contain("reparse");
                }
                HamrSession.TryValidateScenarioPath("arena/level1.json", baseDir, out string? okPath, out _).Should().BeTrue();
                okPath.Should().Be(Path.GetFullPath(Path.Combine(baseDir, "arena/level1.json")));
            }

            // 3. hamr_step.py --schema rejects schema_path outside target_dir and falls back to local schema.json.
            {
                string scriptPath = LocateHamrStepPy();
                string outsideSecret = Path.Combine(_tempDir, "r4_outside_secret.json");
                File.WriteAllText(outsideSecret, "{\"secret\":\"DO_NOT_LEAK\"}");

                string pyDir = Path.Combine(_tempDir, "r4_schema_contain");
                Directory.CreateDirectory(pyDir);
                File.WriteAllText(Path.Combine(pyDir, "schema.json"), "{\"schema_version\":1,\"local\":true}");

                // Absolute external path -> falls back to local schema.json
                File.WriteAllText(Path.Combine(pyDir, "ready.json"), JsonSerializer.Serialize(new { step = 0, schema_path = outsideSecret }));
                var absRes = RunPython(scriptPath, $"--session-dir \"{pyDir}\" --schema --timeout 5");
                absRes.ExitCode.Should().Be(0, absRes.StdErr);
                absRes.StdOut.Should().Contain("\"local\": true");
                absRes.StdOut.Should().NotContain("DO_NOT_LEAK");

                // Relative traversal path -> falls back to local schema.json
                File.WriteAllText(Path.Combine(pyDir, "ready.json"), "{\"step\":0,\"schema_path\":\"../r4_outside_secret.json\"}");
                var relRes = RunPython(scriptPath, $"--session-dir \"{pyDir}\" --schema --timeout 5");
                relRes.ExitCode.Should().Be(0, relRes.StdErr);
                relRes.StdOut.Should().Contain("\"local\": true");
                relRes.StdOut.Should().NotContain("DO_NOT_LEAK");
            }
        }

        [Test]
        public void Round5_DevOpsDeduplication_WindowEventsCap_ReservedNames_TrimmedScenario_CommandSymlink_AndStepPyGuards()
        {
            // 1. Unprivileged dev_ops amplification DoS (100k empty objects < 2 MiB) emits 1 event,
            //    host DrainEvents > MaxWindowEventsPerStep is capped with single "... (truncated)",
            //    and trimmed safeScenarioPath is passed to ApplyScenario.
            {
                string dir = Path.Combine(_tempDir, "r5_devops_and_cap");
                var director = new FakePrivilegedHamrSeat("director", actorId: 1u, teamId: 1u, allowDirectorOps: true);
                var player = new FakeHamrSeat("player", actorId: 2u, teamId: 2u);
                var host = new FakeFullMultiSeatHost(new[] { director, player });
                var session = new HamrSession(
                    host,
                    new HamrSessionOptions(dir)
                    {
                        DefaultCaptureMode = HamrCaptureMode.FrameOnly,
                        WindowEndSettleFrames = 0,
                        EnableVideoEncoding = false
                    },
                    EinherjarRegistry.Default,
                    new FfmpegFrameRecorder(probeOnInit: false));
                session.BeginSession();
                while (session.Phase == HamrSessionPhase.SettlingInitial)
                {
                    session.StepProcessFrame(1.0 / 60.0);
                }

                // Flood player's pending events on step 1 to verify MaxWindowEventsPerStep cap.
                for (int i = 0; i < HamrSession.MaxWindowEventsPerStep + 50; i++)
                {
                    player.PendingEvents.Add($"flood_event_{i}");
                }

                WriteSeatCmd(session, "director", 1, new HamrStepCommand
                {
                    DurationS = 0.05,
                    ScenarioPath = "  scenarios/trimmed.json  ",
                    ExtraCameras = new List<HamrCameraRigDto> { new HamrCameraRigDto { Name = "CON" } }
                });

                string hugeDevOpsJson = "{\"duration_s\":0.05,\"dev_ops\":[" +
                                        string.Join(",", System.Linq.Enumerable.Repeat("{}", 100_000)) +
                                        "]}";
                File.WriteAllText(Path.Combine(session.GetSeatDir("player"), "cmd_0001.json"), hugeDevOpsJson);

                PumpStep(session, host, simDt: 1.0 / 60.0);

                host.LastScenarioPath.Should().Be("scenarios/trimmed.json");

                HamrStepState dir1 = ReadSeatState(session, "director", 1);
                dir1.ExtraCameraClips.Should().ContainSingle();
                dir1.ExtraCameraClips![0].Camera.Should().Be("cam_CON");

                HamrStepState player1 = ReadSeatState(session, "player", 1);
                player.DevOpsApplied.Should().BeEmpty();
                player1.Events.Count.Should().Be(HamrSession.MaxWindowEventsPerStep);
                player1.Events[^1].Should().Be("... (truncated)");
                player1.Events.Count(e => e.Contains("Unauthorized:") && e.Contains("dev_ops")).Should().Be(1);
            }

            // 2. Reserved Windows device names rejected in IsValidSeatId and hamr_step.py --seat.
            {
                foreach (string reserved in new[] { "CON", "con", "PRN", "aux", "NUL", "COM1", "com9", "LPT1", "lpt9" })
                {
                    HamrSession.IsValidSeatId(reserved).Should().BeFalse($"reserved device '{reserved}' must be rejected");
                }
                HamrSession.IsValidSeatId("com0").Should().BeTrue();
                HamrSession.IsValidSeatId("com10").Should().BeTrue();
                HamrSession.IsValidSeatId("con_1").Should().BeTrue();

                string scriptPath = LocateHamrStepPy();
                string pyDir = Path.Combine(_tempDir, "r5_reserved_seat");
                Directory.CreateDirectory(pyDir);
                var pyRes = RunPython(scriptPath, $"--session-dir \"{pyDir}\" --seat NUL --mode intent --intent hold --duration 0 --timeout 1");
                pyRes.ExitCode.Should().NotBe(0);
            }

            // 3. TryLoadCommand rejects symlink / reparse-point cmd_0001.json without escaping seatDir.
            {
                string dir = Path.Combine(_tempDir, "r5_cmd_symlink");
                var host = CreateTwoSeatHost();
                var session = new HamrSession(
                    host,
                    new HamrSessionOptions(dir)
                    {
                        DefaultCaptureMode = HamrCaptureMode.None,
                        EnableVideoEncoding = false
                    },
                    EinherjarRegistry.Default,
                    new FfmpegFrameRecorder(probeOnInit: false));
                session.BeginSession();
                while (session.Phase == HamrSessionPhase.SettlingInitial)
                {
                    session.StepProcessFrame(1.0 / 60.0);
                }

                string outsideCmd = Path.Combine(_tempDir, "r5_outside_cmd.json");
                File.WriteAllText(outsideCmd, "{\"duration_s\":0.1,\"quit\":true}");
                string betaCmd = Path.Combine(session.GetSeatDir("beta"), "cmd_0001.json");
                bool createdSymlink = false;
                try
                {
                    File.CreateSymbolicLink(betaCmd, outsideCmd);
                    createdSymlink = File.Exists(betaCmd);
                }
                catch
                {
                }

                if (createdSymlink)
                {
                    session.StepProcessFrame(0.01);
                    host.StatusChanges.Should().ContainSingle(x => x.SeatId == "beta" && x.Status == HamrSeatStatus.Forfeited);
                    HamrStepState betaTerm = ReadSeatState(session, "beta", 1);
                    betaTerm.SeatStatus.Should().Be(HamrSeatStatus.Forfeited);
                    betaTerm.Events.Should().Contain(e => e.Contains("reparse") || e.Contains("symlink"));
                }
            }

            // 4. hamr_step.py --schema rejects NTFS ADS, directory targets, and > 4 MiB schema.json.
            {
                string scriptPath = LocateHamrStepPy();
                string pyDir = Path.Combine(_tempDir, "r5_schema_guards");
                Directory.CreateDirectory(pyDir);
                Directory.CreateDirectory(Path.Combine(pyDir, "schema_dir"));
                File.WriteAllText(Path.Combine(pyDir, "schema.json"), "{\"schema_version\":1,\"safe_local\":true}");

                File.WriteAllText(Path.Combine(pyDir, "ready.json"), "{\"step\":0,\"schema_path\":\"schema.json:ads\"}");
                var adsRes = RunPython(scriptPath, $"--session-dir \"{pyDir}\" --schema --timeout 2");
                adsRes.ExitCode.Should().Be(0, adsRes.StdErr);
                adsRes.StdOut.Should().Contain("\"safe_local\": true");

                File.WriteAllText(Path.Combine(pyDir, "ready.json"), "{\"step\":0,\"schema_path\":\"\\u00e9:ads\"}");
                var nonAsciiAdsRes = RunPython(scriptPath, $"--session-dir \"{pyDir}\" --schema --timeout 2");
                nonAsciiAdsRes.ExitCode.Should().Be(0, nonAsciiAdsRes.StdErr);
                nonAsciiAdsRes.StdOut.Should().Contain("\"safe_local\": true");

                File.WriteAllText(Path.Combine(pyDir, "ready.json"), "{\"step\":0,\"schema_path\":\"schema_dir\"}");
                var dirRes = RunPython(scriptPath, $"--session-dir \"{pyDir}\" --schema --timeout 2");
                dirRes.ExitCode.Should().Be(0, dirRes.StdErr);
                dirRes.StdOut.Should().Contain("\"safe_local\": true");

                // Oversized schema.json (> 4 MiB) is refused.
                string hugeSchema = "{\"pad\":\"" + new string('a', (4 * 1024 * 1024) + 64) + "\"}";
                File.WriteAllText(Path.Combine(pyDir, "schema.json"), hugeSchema);
                File.WriteAllText(Path.Combine(pyDir, "ready.json"), "{\"step\":0}");
                var hugeRes = RunPython(scriptPath, $"--session-dir \"{pyDir}\" --schema --timeout 1");
                hugeRes.ExitCode.Should().NotBe(0);
            }
        }

        private static FakeMultiSeatHost CreateTwoSeatHost()
        {
            var alpha = new FakeHamrSeat("alpha", actorId: 10u, teamId: 1u);
            var beta = new FakeHamrSeat("beta", actorId: 20u, teamId: 2u);
            return new FakeMultiSeatHost(new[] { alpha, beta });
        }

        private static void WriteSeatCmd(HamrSession session, string seatId, int step, HamrStepCommand cmd)
        {
            string path = Path.Combine(session.GetSeatDir(seatId), $"cmd_{step:D4}.json");
            HamrSession.WriteJsonAtomic(path, cmd);
        }

        private static HamrStepState ReadSeatState(HamrSession session, string seatId, int step)
        {
            return ReadJson<HamrStepState>(Path.Combine(session.GetSeatDir(seatId), $"state_{step:D4}.json"));
        }

        private static T ReadJson<T>(string path)
        {
            File.Exists(path).Should().BeTrue($"expected JSON file at '{path}'");
            return JsonSerializer.Deserialize<T>(File.ReadAllText(path), HamrJson.SerializerOptions)!;
        }

        private static void PumpStep(HamrSession session, FakeMultiSeatHost host, double simDt)
        {
            int guard = 0;
            int targetNextStep = session.NextStepIndex + 1;
            while (session.NextStepIndex < targetNextStep && session.Phase != HamrSessionPhase.Done && guard < 1000)
            {
                if (session.Phase == HamrSessionPhase.RunningWindow)
                {
                    session.StepSimulationTick(simDt);
                }
                session.StepProcessFrame(simDt);
                guard++;
            }
            guard.Should().BeLessThan(1000, "session step pump should converge");
        }

        private static bool PumpStepTrackSettle(HamrSession session, double simDt)
        {
            bool enteredSettle = false;
            int guard = 0;
            int targetNextStep = session.NextStepIndex + 1;
            while (session.NextStepIndex < targetNextStep && session.Phase != HamrSessionPhase.Done && guard < 1000)
            {
                if (session.Phase == HamrSessionPhase.SettlingWindowEnd)
                {
                    enteredSettle = true;
                }
                if (session.Phase == HamrSessionPhase.RunningWindow)
                {
                    session.StepSimulationTick(simDt);
                }
                if (session.Phase == HamrSessionPhase.SettlingWindowEnd)
                {
                    enteredSettle = true;
                }
                session.StepProcessFrame(simDt);
                guard++;
            }
            guard.Should().BeLessThan(1000, "session step pump should converge");
            return enteredSettle;
        }

        private static string LocateHamrStepPy()
        {
            string? dir = TestContext.CurrentContext.TestDirectory;
            while (!string.IsNullOrEmpty(dir))
            {
                string candidate = Path.Combine(dir, "src", "GameCult.Hamr", "tools", "hamr_step.py");
                if (File.Exists(candidate))
                {
                    return candidate;
                }
                dir = Path.GetDirectoryName(dir);
            }
            return Path.GetFullPath(Path.Combine(
                TestContext.CurrentContext.TestDirectory,
                "..", "..", "..", "..", "src", "GameCult.Hamr", "tools", "hamr_step.py"));
        }

        private static (int ExitCode, string StdOut, string StdErr) RunPython(string scriptPath, string args)
        {
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = OperatingSystem.IsWindows() ? "py" : "python3",
                    Arguments = (OperatingSystem.IsWindows() ? "-3 " : "") + $"\"{scriptPath}\" {args}",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                }
            };
            proc.Start();
            Task<string> outTask = proc.StandardOutput.ReadToEndAsync();
            Task<string> errTask = proc.StandardError.ReadToEndAsync();
            proc.WaitForExit(15_000).Should().BeTrue("hamr_step.py should exit within timeout");
            return (proc.ExitCode, outTask.GetAwaiter().GetResult(), errTask.GetAwaiter().GetResult());
        }

        private class FakeMultiSeatHost : IMultiSeatHamrHost
        {
            public readonly List<FakeHamrSeat> SeatList;
            public readonly List<string> Trace = new List<string>();
            public readonly List<(string SeatId, HamrSeatStatus Status)> StatusChanges = new List<(string, HamrSeatStatus)>();
            public int AdvanceTicks { get; private set; }
            public bool QuitRequested { get; private set; }
            public int FlushRenderCount { get; set; }

            public FakeMultiSeatHost(IEnumerable<FakeHamrSeat> seats)
            {
                SeatList = new List<FakeHamrSeat>(seats);
                for (int i = 0; i < SeatList.Count; i++)
                {
                    SeatList[i].ActorImpl.Trace = Trace;
                }
            }

            public IReadOnlyList<IHamrSeat> Seats => SeatList;
            public SmartObjectOntology? Ontology => null;
            public void SyncPauseState(bool paused) { }
            public void FlushRender() => FlushRenderCount++;

            public void AdvanceSimulationTick(double simDt)
            {
                AdvanceTicks++;
                Trace.Add("advance");
                for (int i = 0; i < SeatList.Count; i++)
                {
                    SeatList[i].ActorImpl.AdvanceWorld(simDt);
                }
            }

            public void OnSeatStatusChanged(string seatId, HamrSeatStatus status)
            {
                StatusChanges.Add((seatId, status));
            }

            public void RequestQuit(int exitCode)
            {
                QuitRequested = true;
            }
        }

        private sealed class FakeFullMultiSeatHost : FakeMultiSeatHost, IHamrDirectorHost, IHamrRewindHost, IHamrCameraHost
        {
            private static readonly byte[] TinyPng = new byte[] { 0x89, 0x50, 0x4E, 0x47 };
            public List<string> RecordedBookmarks { get; } = new List<string>();
            public List<HamrBookmarkDto> BookmarkList { get; } = new List<HamrBookmarkDto>();
            public int ApplyScenarioCalls { get; private set; }
            public string? LastScenarioPath { get; private set; }
            public int ScheduleCuesCalls { get; private set; }
            public int RewindCalls { get; private set; }
            public int SetCameraRigCalls { get; private set; }
            public int ReshootCalls { get; private set; }

            public FakeFullMultiSeatHost(IEnumerable<FakeHamrSeat> seats) : base(seats) { }

            public HamrDirectorResult ApplyScenario(string? scenarioPath, JsonElement? inlineScenario)
            {
                ApplyScenarioCalls++;
                LastScenarioPath = scenarioPath;
                return HamrDirectorResult.Ok();
            }

            public HamrDirectorResult ScheduleCues(IReadOnlyList<HamrTimelineCueDto> cues)
            {
                ScheduleCuesCalls++;
                return HamrDirectorResult.Ok();
            }

            public string? ActiveTakeId => "take_01";
            public IReadOnlyList<HamrBookmarkDto> Bookmarks => BookmarkList;

            public HamrBookmarkDto RecordBookmark(string name)
            {
                RecordedBookmarks.Add(name);
                var dto = new HamrBookmarkDto { Name = name, TakeId = "take_01" };
                BookmarkList.Add(dto);
                return dto;
            }

            public HamrRewindResult Rewind(HamrRewindRequestDto request)
            {
                RewindCalls++;
                return HamrRewindResult.Ok(ActiveTakeId, 0, 0.0);
            }

            public void SetCameraRig(HamrCameraRigDto? rig)
            {
                SetCameraRigCalls++;
            }

            public IReadOnlyList<byte[]?> CaptureCameraBatchPng(IReadOnlyList<HamrCameraRigDto> rigs)
            {
                var result = new byte[]?[rigs.Count];
                for (int i = 0; i < rigs.Count; i++)
                {
                    result[i] = TinyPng;
                }
                return result;
            }

            public HamrReshootResult Reshoot(HamrReshootRequestDto request, string outputDir)
            {
                ReshootCalls++;
                return HamrReshootResult.Ok(new List<HamrCameraClipDto>());
            }
        }

        private sealed class FakePrivilegedHamrSeat : FakeHamrSeat, IHamrPrivilegedSeat
        {
            public bool AllowDirectorOps { get; }

            public FakePrivilegedHamrSeat(string seatId, uint actorId, uint teamId, bool allowDirectorOps)
                : base(seatId, actorId, teamId)
            {
                AllowDirectorOps = allowDirectorOps;
            }
        }

        private class FakeHamrSeat : IHamrSeat
        {
            public string SeatId { get; }
            public FakeSeatActor ActorImpl { get; }
            public FakeRichTelemetry RichImpl { get; } = new FakeRichTelemetry();
            public List<HamrDevOp> DevOpsApplied { get; } = new List<HamrDevOp>();
            public List<HamrCollisionEvent> PendingCollisions { get; } = new List<HamrCollisionEvent>();
            public List<string> PendingEvents { get; } = new List<string>();
            public int CaptureFrameCount { get; set; }

            public FakeHamrSeat(string seatId, uint actorId, uint teamId)
            {
                SeatId = seatId;
                ActorImpl = new FakeSeatActor(seatId, actorId, teamId);
            }

            public IEinheri Actor => ActorImpl;
            public IHamrRichTelemetryHost? RichTelemetry => RichImpl;

            public void ApplyDevOp(HamrDevOp op) => DevOpsApplied.Add(op);
            public void SetCamera(float? yawDeg, float? pitchDeg, string? mode) { }
            public string? CaptureFramePng(string outPath)
            {
                CaptureFrameCount++;
                return outPath;
            }

            public void DrainCollisions(List<HamrCollisionEvent> destination)
            {
                destination.AddRange(PendingCollisions);
                PendingCollisions.Clear();
            }

            public void DrainEvents(List<string> destination)
            {
                destination.AddRange(PendingEvents);
                PendingEvents.Clear();
            }
        }

        private sealed class FakeAlertHamrSeat : FakeHamrSeat, IHamrAlertSeat
        {
            public string? PendingAlert { get; set; }

            public FakeAlertHamrSeat(string seatId, uint actorId, uint teamId)
                : base(seatId, actorId, teamId)
            {
            }

            public bool TryConsumeWakeAlert(out string? alertName)
            {
                if (PendingAlert != null)
                {
                    alertName = PendingAlert;
                    PendingAlert = null;
                    return true;
                }
                alertName = null;
                return false;
            }
        }

        private sealed class FakeRichTelemetry : IHamrRichTelemetryHost
        {
            public string SelfName { get; set; } = "Unit";
            public Dictionary<ulong, string> ContactNames { get; } = new Dictionary<ulong, string>();

            public HamrContactDescriptor? DescribeSelf() => new HamrContactDescriptor { DisplayName = SelfName };

            public HamrContactDescriptor? DescribeContact(ulong handleId) =>
                ContactNames.TryGetValue(handleId, out string? name)
                    ? new HamrContactDescriptor { DisplayName = name }
                    : null;

            public void DrainStructuredEvents(List<HamrDigestEventDto> eventsOut) { }
        }

        private sealed class FakeSeatActor : IEinheri
        {
            private readonly string _seatId;
            private readonly uint _actorId;
            private readonly uint _teamId;
            private uint _tick;
            private double _elapsed;
            private Vector3 _position;
            private TacticalIntent _stagedIntent = TacticalIntent.Hold();

            public List<string>? Trace { get; set; }
            public List<TacticalIntentKind> ExecutedIntentKinds { get; } = new List<TacticalIntentKind>();
            public Action<uint, double>? OnTick { get; set; }
            public float Health { get; set; } = 1.0f;
            public ulong? VisibleContactHandle { get; set; }
            public EinheriExecutionFeedback PostStepFeedback { get; set; } = EinheriExecutionFeedback.None;

            public void SetSimTime(uint tick, double elapsed)
            {
                _tick = tick;
                _elapsed = elapsed;
            }

            public FakeSeatActor(string seatId, uint actorId, uint teamId)
            {
                _seatId = seatId;
                _actorId = actorId;
                _teamId = teamId;
            }

            public EinheriCapabilities Capabilities => EinheriCapabilities.Standard3D;

            public IEinheriMotionModel? MotionModel => null;

            public EinheriObservation Observe()
            {
                var tickCtx = new EinheriTickContext(_tick, 1f / 60f, (float)_elapsed, _actorId, _teamId, matchSeed: 42);
                var self = new EinheriSelfState(
                    position: _position,
                    velocity: Vector3.Zero,
                    forward: Vector3.UnitZ,
                    healthRatio: Health,
                    shieldOrArmorRatio: 1.0f,
                    heatOrResourceLoad: 0f,
                    maxSpeed: 20f,
                    maxAccel: 50f,
                    maxWeaponRange: 100f,
                    preferredRange: 40f,
                    is3D: true,
                    canFire: true);
                var contacts = VisibleContactHandle.HasValue
                    ? new[]
                    {
                        new EinheriContact(
                            handleId: VisibleContactHandle.Value,
                            kind: EinheriContactKind.HostileCombatant,
                            flags: EinheriContactFlags.Visible | EinheriContactFlags.HasLineOfSight | EinheriContactFlags.CanEngage,
                            position: _position + new Vector3(10f, 0f, 0f),
                            threatScore: 1.0f,
                            valueScore: 1.0f,
                            positionUncertaintyM: 0f,
                            isLiveSensed: true)
                    }
                    : Array.Empty<EinheriContact>();
                return new EinheriObservation(
                    tickCtx,
                    self,
                    contacts,
                    EinheriZonePressure.None,
                    lastFeedback: PostStepFeedback);
            }

            public EinheriAffordanceEstimate EstimateAffordance(in TacticalIntent intent) => EinheriAffordanceEstimate.Full;

            public EinheriExecutionFeedback Execute(in TacticalIntent intent)
            {
                _stagedIntent = intent;
                ExecutedIntentKinds.Add(intent.Kind);
                Trace?.Add($"exec:{_seatId}");
                return EinheriExecutionFeedback.Accepted(intent.Kind, intent.TargetHandle);
            }

            public void AdvanceWorld(double simDt)
            {
                _tick++;
                _elapsed += simDt;
                OnTick?.Invoke(_tick, _elapsed);
                if (_stagedIntent.Kind == TacticalIntentKind.MoveTo)
                {
                    Vector3 delta = _stagedIntent.TargetPosition - _position;
                    if (delta.LengthSquared() > 1e-4f)
                    {
                        _position += Vector3.Normalize(delta) * (float)(5.0 * simDt);
                    }
                }
            }
        }

        private sealed class FakeLegacySingleSeatHost : IHamrHost
        {
            private readonly FakeSeatActor _actor = new FakeSeatActor("single", 1u, 1u);
            public IEinheri Actor => _actor;
            public SmartObjectOntology? Ontology => null;
            public void SyncPauseState(bool paused) { }
            public void ApplyDevOp(HamrDevOp op) { }
            public void SetCamera(float? yawDeg, float? pitchDeg, string? mode) { }
            public void FlushRender() { }
            public string? CaptureFramePng(string outPath) => null;
            public void DrainCollisions(List<HamrCollisionEvent> destination) { }
            public void DrainEvents(List<string> destination) { }
            public void RequestQuit(int exitCode) { }
        }

        private sealed class CountingBrain : IEinherjarBrain
        {
            public BrainKey Key { get; }
            public int ResetCount { get; private set; }

            public CountingBrain(BrainKey key)
            {
                Key = key;
            }

            public void Reset(int matchSeed, uint actorId, uint teamId)
            {
                ResetCount++;
            }

            public TacticalIntent Decide(in EinheriObservation observation)
            {
                return TacticalIntent.Hold();
            }
        }
    }
}
