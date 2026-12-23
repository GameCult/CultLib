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
    public sealed class PolicySourceHamrTests
    {
        private string _tempDir = string.Empty;

        private enum DockState { Undocked, Docked }
        private enum DockVerb { Dock }

        [SetUp]
        public void SetUp()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "hamr-policy-source-tests-" + Guid.NewGuid().ToString("N"));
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
        public void PolicySource_RunsTransactionally_RejectsInvalidWithLineCol_AndRejectsBothPayloads()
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
            var session = new HamrSession(host, new HamrSessionOptions(_tempDir)
            {
                InitialSettleFrames = 0,
                WindowEndSettleFrames = 0,
                EnableVideoEncoding = false
            }, EinherjarRegistry.Default, new FfmpegFrameRecorder(probeOnInit: false));
            session.BeginSession();
            PumpUntilPhase(session, host, HamrSessionPhase.IdleWaitingForCommand, 1.0 / 60.0);

            // 1. Valid Pythonic policy_source without explicit Mode resolves to HamrMode.Policy and runs
            const string validPy = """
                policy "py_station":
                    has_station = nearest_objective.exists
                    if has_station and not (self.health < 0.1):
                        interact_objective(nearest_objective, affordance="dock")
                    else:
                        hold()
                """;
            WriteStep(1, new HamrStepCommand
            {
                DurationS = 0.2,
                PolicySource = validPy
            });

            HamrStepState s1 = RunStep(session, host, 1, 1.0 / 60.0);
            s1.Mode.Should().Be(HamrMode.Policy);
            s1.WindowEndReason.Should().Be(HamrWindowEndReason.DurationElapsed);
            s1.ActiveIntentKind.Should().Be(TacticalIntentKind.InteractObjective);
            actor.LastIntent.Affordance.Should().Be((AffordanceHandle)dockHandle);
            s1.PolicyTelemetry.Should().NotBeNull();
            s1.PolicyTelemetry!.PolicyName.Should().Be("py_station");

            int ticksBeforeInvalid = actor.ExecutedCount;
            int devOpsBeforeInvalid = host.AppliedDevOps.Count;
            int flushBeforeInvalid = host.FlushCount;

            // 2. Invalid syntax in policy_source rejects transactionally BEFORE DevOps/flush/ticks with line:col
            WriteStep(2, new HamrStepCommand
            {
                DurationS = 1.0,
                LookYawDeg = 45f,
                DevOps = new List<HamrDevOp> { new HamrDevOp { Teleport = new[] { 10f, 0f, 10f } } },
                PolicySource = "rule bad:\n\thold()\n"
            });

            HamrStepState s2 = RunStep(session, host, 2, 1.0 / 60.0);
            s2.WindowEndReason.Should().Be(HamrWindowEndReason.PolicyCompileError);
            s2.PolicyTelemetry.Should().NotBeNull();
            s2.PolicyTelemetry!.CompileError.Should().Contain("@2:1]");
            session.IsSimulationPaused.Should().BeTrue();
            actor.ExecutedCount.Should().Be(ticksBeforeInvalid);
            host.AppliedDevOps.Count.Should().Be(devOpsBeforeInvalid);
            host.FlushCount.Should().Be(flushBeforeInvalid);
            host.LastCameraYaw.Should().BeNull();

            // 3. Prior valid Pythonic policy is STILL active on resume
            WriteStep(3, new HamrStepCommand { DurationS = 0.1, Mode = HamrMode.Policy });
            HamrStepState s3 = RunStep(session, host, 3, 1.0 / 60.0);
            s3.WindowEndReason.Should().Be(HamrWindowEndReason.DurationElapsed);
            s3.PolicyTelemetry!.PolicyName.Should().Be("py_station");

            // 4. Supplying BOTH policy and policy_source is rejected before DevOps/unpausing
            WriteStep(4, new HamrStepCommand
            {
                DurationS = 1.0,
                DevOps = new List<HamrDevOp> { new HamrDevOp { Reset = true } },
                Policy = new HamrPolicyDto
                {
                    Branches = new List<HamrPolicyBranchDto>
                    {
                        new HamrPolicyBranchDto { Name = "h", Action = new HamrPolicyActionDto { Kind = TacticalIntentKind.Hold } }
                    }
                },
                PolicySource = "rule h:\n  hold()\n"
            });

            HamrStepState s4 = RunStep(session, host, 4, 1.0 / 60.0);
            s4.WindowEndReason.Should().Be(HamrWindowEndReason.PolicyCompileError);
            s4.PolicyTelemetry!.CompileError.Should().Contain("policy").And.Contain("policy_source");
            host.AppliedDevOps.Count.Should().Be(devOpsBeforeInvalid);
            session.IsSimulationPaused.Should().BeTrue();

            // 5. Supplying BOTH policy and policy_source is STILL rejected even when Mode != Policy (e.g. Mode = Raw)
            WriteStep(5, new HamrStepCommand
            {
                DurationS = 0.5,
                Mode = HamrMode.Raw,
                Raw = new HamrRawInputDto { Throttle = 1.0f },
                DevOps = new List<HamrDevOp> { new HamrDevOp { Reset = true } },
                Policy = new HamrPolicyDto
                {
                    Branches = new List<HamrPolicyBranchDto>
                    {
                        new HamrPolicyBranchDto { Name = "h", Action = new HamrPolicyActionDto { Kind = TacticalIntentKind.Hold } }
                    }
                },
                PolicySource = "rule bad:\n\thold()\n"
            });

            HamrStepState s5 = RunStep(session, host, 5, 1.0 / 60.0);
            s5.WindowEndReason.Should().Be(HamrWindowEndReason.PolicyCompileError);
            s5.PolicyTelemetry!.CompileError.Should().Contain("policy").And.Contain("policy_source");
            host.AppliedDevOps.Count.Should().Be(devOpsBeforeInvalid);
            session.IsSimulationPaused.Should().BeTrue();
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
            private EinheriExecutionFeedback _feedback = EinheriExecutionFeedback.None;

            public uint Tick { get; private set; }
            public float Elapsed { get; private set; }
            public float Health { get; set; } = 1.0f;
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

            public void StepClock(double dt)
            {
                Tick++;
                Elapsed += (float)dt;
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
