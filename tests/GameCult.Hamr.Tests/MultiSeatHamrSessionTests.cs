using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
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
                EnableVideoEncoding = false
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
            session.NextStepIndex.Should().Be(3);

            // Zero DevOps and zero ticks ran.
            host.AdvanceTicks.Should().Be(ticksAfterStep1);
            host.SeatList[0].DevOpsApplied.Should().BeEmpty();
            host.SeatList[1].DevOpsApplied.Should().BeEmpty();

            HamrStepState alpha2 = ReadSeatState(session, "alpha", 2);
            HamrStepState beta2 = ReadSeatState(session, "beta", 2);

            beta2.WindowEndReason.Should().Be(HamrWindowEndReason.PolicyCompileError);
            beta2.PolicyTelemetry.Should().NotBeNull();
            beta2.PolicyTelemetry!.CompileError.Should().NotBeNullOrEmpty();

            alpha2.WindowEndReason.Should().Be(HamrWindowEndReason.PeerWindowEnded);
            alpha2.PolicyTelemetry.Should().BeNull();
            alpha2.Events.Should().BeEmpty();
            string alphaRaw = File.ReadAllText(Path.Combine(session.GetSeatDir("alpha"), "state_0002.json"));
            alphaRaw.Should().NotContain("nonexistent_sensor");
            alphaRaw.Should().NotContain("compile_error");

            // Step 3: Prior policies are preserved on both seats when resuming without payload.
            WriteSeatCmd(session, "alpha", 3, new HamrStepCommand { DurationS = 0.1, Mode = HamrMode.Policy });
            WriteSeatCmd(session, "beta", 3, new HamrStepCommand { DurationS = 0.1, Mode = HamrMode.Policy });
            PumpStep(session, host, simDt: 1.0 / 60.0);

            HamrStepState alpha3 = ReadSeatState(session, "alpha", 3);
            HamrStepState beta3 = ReadSeatState(session, "beta", 3);
            alpha3.WindowEndReason.Should().Be(HamrWindowEndReason.DurationElapsed);
            alpha3.PolicyTelemetry!.PolicyName.Should().Be("steady");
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

            // Step 2: Alpha continues solo while Beta runs Hold.
            WriteSeatCmd(discSession, "alpha", 2, new HamrStepCommand
            {
                DurationS = 0.1,
                Mode = HamrMode.Intent,
                Intent = new HamrIntentDto { Kind = TacticalIntentKind.MoveTo, Position = new[] { 20f, 0f, 0f } }
            });
            PumpStep(discSession, discHost, simDt: 1.0 / 60.0);
            ReadSeatState(discSession, "beta", 2).ActiveIntentKind.Should().Be(TacticalIntentKind.Hold);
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
                EnableVideoEncoding = false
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

            HamrStepState betaQuit2 = ReadSeatState(quitSession, "beta", 2);
            betaQuit2.SeatStatus.Should().Be(HamrSeatStatus.Quit);
            betaQuit2.PolicyTelemetry.Should().BeNull();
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
            ReadSeatState(quitSession, "beta", 2).LastFramePath.Should().BeNull();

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
                    EnableVideoEncoding = false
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

        private sealed class FakeMultiSeatHost : IMultiSeatHamrHost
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

        private sealed class FakeHamrSeat : IHamrSeat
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
            public float Health { get; set; } = 1.0f;
            public ulong? VisibleContactHandle { get; set; }
            public EinheriExecutionFeedback PostStepFeedback { get; set; } = EinheriExecutionFeedback.None;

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
                Trace?.Add($"exec:{_seatId}");
                return EinheriExecutionFeedback.Accepted(intent.Kind, intent.TargetHandle);
            }

            public void AdvanceWorld(double simDt)
            {
                _tick++;
                _elapsed += simDt;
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
