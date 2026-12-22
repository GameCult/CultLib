using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text.Json;
using FluentAssertions;
using GameCult.Einherjar;
using NUnit.Framework;

namespace GameCult.Hamr.Tests
{
    [TestFixture]
    public sealed class PolicyHamrTests
    {
        private string _tempDir = string.Empty;

        private enum DockState { Undocked, Docked }
        private enum DockVerb { Dock }

        [SetUp]
        public void SetUp()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "hamr-policy-tests-" + Guid.NewGuid().ToString("N"));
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
        public void JsonRoundTrip_PolicyAndBreakWhenForms_DeserializeCleanly()
        {
            const string jsonStringBreak = """
                {
                  "duration_s": 2.0,
                  "mode": "policy",
                  "break_when": "self.health < 0.2",
                  "policy": {
                    "name": "rover_v1",
                    "vars": {
                      "low_hp": "self.health < 0.35"
                    },
                    "branches": [
                      {
                        "name": "retreat",
                        "when": "low_hp",
                        "hysteresis": { "expr": "self.health", "enter": 0.35, "exit": 0.70 },
                        "min_dwell_s": 0.5,
                        "cooldown_s": 1.0,
                        "interrupt": true,
                        "action": { "kind": "retreat_and_repair", "position": [0, 0, 0] }
                      },
                      {
                        "name": "combat",
                        "branches": [
                          {
                            "name": "dock_station",
                            "when": "nearest_objective.exists",
                            "action": {
                              "kind": "interact_objective",
                              "target": "nearest_objective",
                              "affordance_name": "dock"
                            }
                          }
                        ]
                      }
                    ]
                  }
                }
                """;

            HamrStepCommand cmd = JsonSerializer.Deserialize<HamrStepCommand>(jsonStringBreak, HamrJson.SerializerOptions)!;
            cmd.Mode.Should().Be(HamrMode.Policy);
            cmd.BreakWhen.Should().HaveCount(1);
            cmd.BreakWhen![0].When.Should().Be("self.health < 0.2");
            cmd.Policy.Should().NotBeNull();
            cmd.Policy!.Vars.Should().HaveCount(1);
            cmd.Policy.Vars![0].Name.Should().Be("low_hp");
            cmd.Policy.Branches.Should().HaveCount(2);

            const string jsonSingleObjAndArrayVars = """
                {
                  "duration_s": 1.0,
                  "break_when": { "label": "hp_drop", "when": "self.health < 0.5", "min_elapsed_s": 0.25, "on_edge": true },
                  "policy": {
                    "vars": [ { "name": "x", "expr": "1 + 2" } ],
                    "branches": [ { "name": "hold", "action": { "kind": "hold" } } ]
                  }
                }
                """;

            HamrStepCommand cmd2 = JsonSerializer.Deserialize<HamrStepCommand>(jsonSingleObjAndArrayVars, HamrJson.SerializerOptions)!;
            cmd2.BreakWhen.Should().HaveCount(1);
            cmd2.BreakWhen![0].GetEffectiveName(0).Should().Be("hp_drop");
            cmd2.BreakWhen[0].MinElapsedS.Should().Be(0.25f);
            cmd2.BreakWhen[0].OnEdge.Should().BeTrue();

            const string jsonArrayBreak = """
                {
                  "break_when": [
                    "window.elapsed > 0.5",
                    { "name": "done", "when": "feedback.completed" }
                  ]
                }
                """;
            HamrStepCommand cmd3 = JsonSerializer.Deserialize<HamrStepCommand>(jsonArrayBreak, HamrJson.SerializerOptions)!;
            cmd3.BreakWhen.Should().HaveCount(2);
            cmd3.BreakWhen![1].GetEffectiveName(1).Should().Be("done");
        }

        [Test]
        public void PolicyMode_AffordanceResolution_TransactionalCompileError_AndTelemetry()
        {
            var builder = new SmartObjectOntologyBuilder();
            SmartObjectArchetype<DockVerb> arch = builder.DefineArchetype<DockVerb>(interactionRange: 10f);
            StateVar<DockState> dockVar = arch.AddStateVar<DockState>();
            AffordanceHandle<DockVerb> dockHandle = arch.AddAffordance(
                DockVerb.Dock,
                when: dockVar.Is(DockState.Undocked),
                then: dockVar.Set(DockState.Docked));
            SmartObjectOntology ontology = builder.Build();
            SmartObjectSnapshot dockSnap = arch.Snapshot(dockVar.Set(DockState.Undocked));

            var actor = new TestActor(ontology, dockSnap);
            var host = new TestHost(actor, ontology);
            var session = CreateSession(host);
            session.BeginSession();
            PumpUntilPhase(session, host, HamrSessionPhase.IdleWaitingForCommand, 1.0 / 60.0);

            // Step 1: Valid policy using affordance_name "dock" and vars -> populates full policy_telemetry
            WriteStep(1, new HamrStepCommand
            {
                DurationS = 0.25,
                Mode = HamrMode.Policy,
                Policy = new HamrPolicyDto
                {
                    Name = "station_policy",
                    Vars = new List<HamrPolicyVarDto>
                    {
                        new HamrPolicyVarDto { Name = "has_station", Expr = "nearest_objective.exists" }
                    },
                    Branches = new List<HamrPolicyBranchDto>
                    {
                        new HamrPolicyBranchDto
                        {
                            Name = "dock_group",
                            Branches = new List<HamrPolicyBranchDto>
                            {
                                new HamrPolicyBranchDto
                                {
                                    Name = "dock_now",
                                    When = "has_station",
                                    MinDwellS = 1.0f,
                                    Action = new HamrPolicyActionDto
                                    {
                                        Kind = TacticalIntentKind.InteractObjective,
                                        Target = "nearest_objective",
                                        AffordanceName = "dock"
                                    }
                                }
                            }
                        }
                    }
                }
            });

            HamrStepState s1 = RunStep(session, host, 1, 1.0 / 60.0);
            s1.Mode.Should().Be(HamrMode.Policy);
            s1.WindowEndReason.Should().Be(HamrWindowEndReason.DurationElapsed);
            s1.ActiveIntentKind.Should().Be(TacticalIntentKind.InteractObjective);
            actor.LastIntent.Affordance.Should().Be((AffordanceHandle)dockHandle);
            s1.PolicyTelemetry.Should().NotBeNull();
            s1.PolicyTelemetry!.PolicyName.Should().Be("station_policy");
            s1.PolicyTelemetry.ActiveBranch.Should().Be("dock_now");
            s1.PolicyTelemetry.ActivePath.Should().Equal("dock_group", "dock_now");
            s1.PolicyTelemetry.Vars["has_station"].Should().Be(1f);
            s1.PolicyTelemetry.Branches.Should().HaveCount(2);
            s1.PolicyTelemetry.Branches[1].Activations.Should().Be(1u);
            s1.PolicyTelemetry.Branches[1].ActiveTimeS.Should().BeGreaterThan(0.2f);
            s1.PolicyTelemetry.Branches[1].DwellRemainingS.Should().BeGreaterThan(0.5f);

            int ticksBeforeInvalid = actor.ExecutedCount;
            int devOpsBeforeInvalid = host.AppliedDevOps.Count;
            int flushBeforeInvalid = host.FlushCount;

            // Step 2: Invalid policy (unresolved affordance + DevOp + Camera) -> transactional rejection BEFORE DevOp/Flush/ticks!
            WriteStep(2, new HamrStepCommand
            {
                DurationS = 1.0,
                Mode = HamrMode.Policy,
                LookYawDeg = 90f,
                DevOps = new List<HamrDevOp> { new HamrDevOp { Teleport = new[] { 999f, 0f, 999f } } },
                Policy = new HamrPolicyDto
                {
                    Branches = new List<HamrPolicyBranchDto>
                    {
                        new HamrPolicyBranchDto
                        {
                            Name = "bad",
                            Action = new HamrPolicyActionDto
                            {
                                Kind = TacticalIntentKind.InteractObjective,
                                Target = "nearest_objective",
                                AffordanceName = "nonexistent_affordance"
                            }
                        }
                    }
                }
            });

            HamrStepState s2 = RunStep(session, host, 2, 1.0 / 60.0);
            s2.Step.Should().Be(2);
            s2.WindowEndReason.Should().Be(HamrWindowEndReason.PolicyCompileError);
            s2.PolicyTelemetry.Should().NotBeNull();
            s2.PolicyTelemetry!.CompileError.Should().Contain("nonexistent_affordance");
            session.IsSimulationPaused.Should().BeTrue();
            actor.ExecutedCount.Should().Be(ticksBeforeInvalid);
            host.AppliedDevOps.Count.Should().Be(devOpsBeforeInvalid);
            host.FlushCount.Should().Be(flushBeforeInvalid);
            host.LastCameraYaw.Should().BeNull();

            // Step 3: Resume omitted policy -> prior valid "station_policy" is STILL intact!
            WriteStep(3, new HamrStepCommand
            {
                DurationS = 0.1,
                Mode = HamrMode.Policy
            });

            HamrStepState s3 = RunStep(session, host, 3, 1.0 / 60.0);
            s3.WindowEndReason.Should().Be(HamrWindowEndReason.DurationElapsed);
            s3.PolicyTelemetry!.PolicyName.Should().Be("station_policy");
            s3.PolicyTelemetry.ActiveBranch.Should().Be("dock_now");
            s3.PolicyTelemetry.Branches[1].Activations.Should().Be(1u); // resumed without reset!

            // Step 4: Switch to Raw clears active policy brain, so subsequent Policy without payload fails cleanly
            WriteStep(4, new HamrStepCommand { DurationS = 0.05, Mode = HamrMode.Raw, Raw = new HamrRawInputDto { Throttle = 0.5f } });
            RunStep(session, host, 4, 1.0 / 60.0);

            WriteStep(5, new HamrStepCommand { DurationS = 0.1, Mode = HamrMode.Policy });
            HamrStepState s5 = RunStep(session, host, 5, 1.0 / 60.0);
            s5.WindowEndReason.Should().Be(HamrWindowEndReason.PolicyCompileError);

            // Step 6: Ontology == null rejects non-empty affordance_name with PolicyCompileError
            var noOntHost = new TestHost(new TestActor(null, default), ontology: null);
            var dir2 = Path.Combine(_tempDir, "no-ont");
            Directory.CreateDirectory(dir2);
            var sNoOnt = new HamrSession(noOntHost, new HamrSessionOptions(dir2)
            {
                InitialSettleFrames = 0,
                WindowEndSettleFrames = 0,
                EnableVideoEncoding = false
            }, EinherjarRegistry.Default, new FfmpegFrameRecorder(probeOnInit: false));
            sNoOnt.BeginSession();
            PumpUntilPhase(sNoOnt, noOntHost, HamrSessionPhase.IdleWaitingForCommand, 1.0 / 60.0);
            HamrSession.WriteJsonAtomic(Path.Combine(dir2, "cmd_0001.json"), new HamrStepCommand
            {
                DurationS = 0.5,
                Mode = HamrMode.Policy,
                Policy = new HamrPolicyDto
                {
                    Branches = new List<HamrPolicyBranchDto>
                    {
                        new HamrPolicyBranchDto
                        {
                            Name = "try_aff",
                            Action = new HamrPolicyActionDto
                            {
                                Kind = TacticalIntentKind.InteractObjective,
                                Target = "nearest_objective",
                                AffordanceName = "dock"
                            }
                        }
                    }
                }
            });
            PumpUntilPhase(sNoOnt, noOntHost, HamrSessionPhase.IdleWaitingForCommand, 1.0 / 60.0);
            HamrStepState noOntState = JsonSerializer.Deserialize<HamrStepState>(
                File.ReadAllText(Path.Combine(dir2, "state_0001.json")),
                HamrJson.SerializerOptions)!;
            noOntState.WindowEndReason.Should().Be(HamrWindowEndReason.PolicyCompileError);
        }

        [Test]
        public void BranchInterrupt_InitialTickSuppression_And_ResumeContinuity()
        {
            var actor = new TestActor(null, default) { Health = 0.2f };
            var host = new TestHost(actor, ontology: null);
            var session = CreateSession(host);
            session.BeginSession();
            PumpUntilPhase(session, host, HamrSessionPhase.IdleWaitingForCommand, 1.0 / 60.0);

            var retreatPolicy = new HamrPolicyDto
            {
                Name = "interrupt_test",
                InterruptOnInitialTick = false,
                Branches = new List<HamrPolicyBranchDto>
                {
                    new HamrPolicyBranchDto
                    {
                        Name = "retreat",
                        When = "self.health < 0.4",
                        Interrupt = true,
                        Action = new HamrPolicyActionDto { Kind = TacticalIntentKind.RetreatAndRepair }
                    },
                    new HamrPolicyBranchDto
                    {
                        Name = "patrol",
                        Action = new HamrPolicyActionDto { Kind = TacticalIntentKind.MoveTo, Position = new[] { 20f, 0f, 0f } }
                    }
                }
            };

            // Step 1: Already in retreat on tick 1 -> InterruptOnInitialTick=false suppresses interrupt!
            WriteStep(1, new HamrStepCommand { DurationS = 0.1, Mode = HamrMode.Policy, Policy = retreatPolicy });
            HamrStepState s1 = RunStep(session, host, 1, 1.0 / 60.0);
            s1.WindowEndReason.Should().Be(HamrWindowEndReason.DurationElapsed);
            s1.PolicyTelemetry!.ActiveBranch.Should().Be("retreat");

            // Step 2: Heal to 1.0 (exits retreat -> patrol), then damage mid-window -> rising edge triggers BranchInterrupt!
            actor.Health = 1.0f;
            actor.DamageAfterTicks = 5;
            actor.DamageHealth = 0.2f;
            WriteStep(2, new HamrStepCommand { DurationS = 2.0, Mode = HamrMode.Policy });
            HamrStepState s2 = RunStep(session, host, 2, 1.0 / 60.0);
            s2.WindowEndReason.Should().Be(HamrWindowEndReason.BranchInterrupt);
            s2.InterruptBranch.Should().Be("retreat");
            s2.SimTimeS.Should().BeLessThan(0.5);

            // Step 3: InterruptOnInitialTick=true fires immediately on tick 1
            retreatPolicy.InterruptOnInitialTick = true;
            actor.DamageAfterTicks = 0;
            actor.Health = 0.2f;
            WriteStep(3, new HamrStepCommand { DurationS = 2.0, Mode = HamrMode.Policy, Policy = retreatPolicy });
            HamrStepState s3 = RunStep(session, host, 3, 1.0 / 60.0);
            s3.WindowEndReason.Should().Be(HamrWindowEndReason.BranchInterrupt);
            s3.InterruptBranch.Should().Be("retreat");
            s3.SimTimeS.Should().BeLessThan(0.5);
        }

        [Test]
        public void BreakWhen_CrossMode_MinElapsed_And_PostDevOpOnEdgeBaseline()
        {
            var actor = new TestActor(null, default) { Health = 0.15f };
            var host = new TestHost(actor, ontology: null);
            var session = CreateSession(host);
            session.BeginSession();
            PumpUntilPhase(session, host, HamrSessionPhase.IdleWaitingForCommand, 1.0 / 60.0);

            // Step 1: Actor starts with Health=0.15 (self.health < 0.3 is TRUE).
            // DevOp Reset heals Health back to 1.0 BEFORE baseline sampling!
            // Then DamageAfterTicks=12 drops Health to 0.2 -> on_edge fires AFTER min_elapsed_s=0.1s!
            actor.DamageAfterTicks = 12;
            actor.DamageHealth = 0.2f;

            WriteStep(1, new HamrStepCommand
            {
                DurationS = 2.0,
                Mode = HamrMode.Brain,
                BrainId = "goap",
                DevOps = new List<HamrDevOp> { new HamrDevOp { Reset = true } },
                BreakWhen = new List<HamrBreakRuleDto>
                {
                    new HamrBreakRuleDto
                    {
                        Name = "hp_edge_break",
                        When = "self.health < 0.3",
                        MinElapsedS = 0.1f,
                        OnEdge = true
                    }
                }
            });

            HamrStepState s1 = RunStep(session, host, 1, 1.0 / 60.0);
            s1.Mode.Should().Be(HamrMode.Brain);
            s1.WindowEndReason.Should().Be(HamrWindowEndReason.BreakWhen);
            s1.BreakRuleTriggered.Should().Be("hp_edge_break");
            s1.SimTimeS.Should().BeGreaterThanOrEqualTo(0.18);
            s1.SimTimeS.Should().BeLessThan(0.5);

            // Step 2: DevOp puts actor into low-HP BEFORE window starts, with on_edge=true.
            // Because baseline is sampled AFTER ApplyDevOp, _prevBreakTruth starts TRUE, so on_edge=true must NOT fire!
            actor.DamageAfterTicks = 0;
            WriteStep(2, new HamrStepCommand
            {
                DurationS = 0.3,
                Mode = HamrMode.Intent,
                Intent = new HamrIntentDto { Kind = TacticalIntentKind.Hold },
                DevOps = new List<HamrDevOp> { new HamrDevOp { CustomOp = "set_low_hp" } },
                BreakWhen = new List<HamrBreakRuleDto>
                {
                    new HamrBreakRuleDto
                    {
                        Name = "already_low",
                        When = "self.health < 0.3",
                        OnEdge = true
                    }
                }
            });

            HamrStepState s2 = RunStep(session, host, 2, 1.0 / 60.0);
            s2.WindowEndReason.Should().Be(HamrWindowEndReason.DurationElapsed);
            s2.BreakRuleTriggered.Should().BeNull();

            // Step 3: Raw mode + min_elapsed_s gate on continuous condition
            WriteStep(3, new HamrStepCommand
            {
                DurationS = 1.0,
                Mode = HamrMode.Raw,
                Raw = new HamrRawInputDto { Throttle = 1.0f },
                BreakWhen = new List<HamrBreakRuleDto>
                {
                    new HamrBreakRuleDto
                    {
                        Label = "min_time_raw",
                        When = "self.health < 0.3",
                        MinElapsedS = 0.25f,
                        OnEdge = false
                    }
                }
            });

            HamrStepState s3 = RunStep(session, host, 3, 1.0 / 60.0);
            s3.Mode.Should().Be(HamrMode.Raw);
            s3.WindowEndReason.Should().Be(HamrWindowEndReason.BreakWhen);
            s3.BreakRuleTriggered.Should().Be("min_time_raw");
        }

        private HamrSession CreateSession(TestHost host)
        {
            var options = new HamrSessionOptions(_tempDir)
            {
                InitialSettleFrames = 0,
                WindowEndSettleFrames = 0,
                EnableVideoEncoding = false
            };
            return new HamrSession(host, options, EinherjarRegistry.Default, new FfmpegFrameRecorder(probeOnInit: false));
        }

        private void WriteStep(int step, HamrStepCommand cmd)
        {
            HamrSession.WriteJsonAtomic(Path.Combine(_tempDir, $"cmd_{step:D4}.json"), cmd);
        }

        private HamrStepState RunStep(HamrSession session, TestHost host, int step, double simDt)
        {
            PumpUntilPhase(session, host, HamrSessionPhase.IdleWaitingForCommand, simDt);
            return JsonSerializer.Deserialize<HamrStepState>(
                File.ReadAllText(Path.Combine(_tempDir, $"state_{step:D4}.json")),
                HamrJson.SerializerOptions)!;
        }

        private static void PumpUntilPhase(HamrSession session, TestHost host, HamrSessionPhase target, double simDt)
        {
            for (int i = 0; i < 600; i++)
            {
                session.StepProcessFrame(simDt);
                if (session.Phase == target)
                {
                    return;
                }
                if (!session.IsSimulationPaused && session.Phase == HamrSessionPhase.RunningWindow)
                {
                    host.ActorImpl.StepClock(simDt);
                    session.StepSimulationTick(simDt);
                }
            }
            Assert.Fail($"Did not reach phase {target}; stuck in {session.Phase}.");
        }

        private sealed class TestActor : IEinheri
        {
            private readonly SmartObjectOntology? _ontology;
            private readonly EinheriContact[] _contacts;
            private int _ticksSinceDamageArm;
            private EinheriExecutionFeedback _feedback = EinheriExecutionFeedback.None;

            public uint Tick { get; private set; }
            public float Elapsed { get; private set; }
            public float Health { get; set; } = 1.0f;
            public int DamageAfterTicks { get; set; }
            public float DamageHealth { get; set; } = 0.2f;
            public int ExecutedCount { get; private set; }
            public TacticalIntent LastIntent { get; private set; }

            public TestActor(SmartObjectOntology? ontology, SmartObjectSnapshot dockSnap)
            {
                _ontology = ontology;
                _contacts = new[]
                {
                    new EinheriContact(2001UL, EinheriContactKind.Objective, EinheriContactFlags.Visible | EinheriContactFlags.IsPriority, new Vector3(12f, 0f, 0f), smartObject: dockSnap)
                };
            }

            public EinheriCapabilities Capabilities => EinheriCapabilities.Standard3D;
            public IEinheriMotionModel? MotionModel => null;

            public void ResetState()
            {
                Health = 1.0f;
                _ticksSinceDamageArm = 0;
                _feedback = EinheriExecutionFeedback.None;
            }

            public void StepClock(double dt)
            {
                Tick++;
                Elapsed += (float)dt;
                if (DamageAfterTicks > 0)
                {
                    _ticksSinceDamageArm++;
                    if (_ticksSinceDamageArm >= DamageAfterTicks)
                    {
                        Health = DamageHealth;
                    }
                }
            }

            public EinheriObservation Observe()
            {
                return new EinheriObservation(
                    new EinheriTickContext(Tick, 1f / 60f, Elapsed, 101u, 1u, 42),
                    new EinheriSelfState(Vector3.Zero, Vector3.Zero, Vector3.UnitZ, healthRatio: Health),
                    _contacts,
                    EinheriZonePressure.None,
                    _feedback,
                    MotionModel,
                    _ontology);
            }

            public EinheriAffordanceEstimate EstimateAffordance(in TacticalIntent intent)
            {
                EinheriObservation obs = Observe();
                return EinheriAffordance.Estimate(Capabilities, in intent, in obs);
            }

            public EinheriExecutionFeedback Execute(in TacticalIntent intent)
            {
                ExecutedCount++;
                LastIntent = intent;
                _feedback = EinheriExecutionFeedback.Accepted(intent.Kind, intent.TargetHandle);
                return _feedback;
            }
        }

        private sealed class TestHost : IHamrHost
        {
            public TestActor ActorImpl { get; }
            public IEinheri Actor => ActorImpl;
            public SmartObjectOntology? Ontology { get; }
            public List<HamrDevOp> AppliedDevOps { get; } = new List<HamrDevOp>();
            public int FlushCount { get; private set; }
            public float? LastCameraYaw { get; private set; }

            public TestHost(TestActor actor, SmartObjectOntology? ontology)
            {
                ActorImpl = actor;
                Ontology = ontology;
            }

            public void ApplyDevOp(HamrDevOp op)
            {
                AppliedDevOps.Add(op);
                if (op.Reset)
                {
                    ActorImpl.ResetState();
                }
                if (op.CustomOp == "set_low_hp")
                {
                    ActorImpl.Health = 0.15f;
                }
            }

            public void SetCamera(float? yawDeg, float? pitchDeg, string? mode)
            {
                LastCameraYaw = yawDeg;
            }

            public void SyncPauseState(bool paused) { }
            public void FlushRender() { FlushCount++; }
            public string? CaptureFramePng(string outPath) => null;
            public void DrainCollisions(List<HamrCollisionEvent> destination) { }
            public void DrainEvents(List<string> destination) { }
            public void RequestQuit(int exitCode) { }
        }
    }
}
